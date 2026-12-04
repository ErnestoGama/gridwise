# 0008. Alert acknowledgment workflow

- **Status:** Accepted
- **Date:** 2026-12-04

## Context

Alerts are raised and superseded by the worker (ADR 0007). Operators need to
say "I'm looking at this" and "this is done", without two people overwriting
each other and without losing what happened. The worker keeps re-evaluating
days, so it can supersede an alert someone is already working on.

## Decision

1. **Three statuses.** `open` → `acknowledged` → `resolved`; an open alert
   can also be resolved directly. Nothing moves back: a resolved alert is
   final, and a new anomaly raises a new alert.
2. **Operator resolutions need a note.** Operators resolve with
   `action_taken` or `expected_usage` and a note (1–500 characters, no
   control characters except line breaks and tabs). `superseded` stays the
   worker's: it never carries an operator or a note. Acknowledging can carry
   an optional note.
3. **Versions instead of last-write-wins.** `alerts.version` starts at 1 and
   every change adds one; it is an EF Core concurrency token. Callers send the
   version they saw: a different version is `409 stale_version`, a move the
   status does not allow is `409 invalid_transition`. The worker bumps the
   version when it supersedes, so a tab opened before that cannot resolve the
   alert afterwards.
4. **Append-only history.** `alert_events` stores one row per change
   (`acknowledged`, `resolved`, `superseded`) with the version it produced,
   the actor (null for the worker), resolution and note. A unique
   `(alert_id, version)` index makes two writers from the same version
   impossible even outside EF; a trigger refuses updates and deletes. The
   raise itself is version 1 on the alert row. The API's detail shows the
   whole history.
5. **Superseding acknowledged alerts.** The worker resolves open and
   acknowledged alerts of superseded anomalies alike (the acknowledgment
   stays on the row); alerts an operator already resolved are left alone and
   are not linked as replaced. `resolved_at` is never earlier than the raise
   or the acknowledgment, even when the run took its clock before an operator
   acted; the API does the same against its own clock.
6. **Every member can act.** Acknowledging and resolving need the operator
   role, the lowest one: the people watching alerts are the ones who respond.
   Acting users stay referenced (foreign keys with `RESTRICT`).
7. **Notes are not logged.** Logs carry alert, organization, change type and
   version only.

## Consequences

- `Down` of the migration refuses while any alert holds operator work, so a
  rollback never silently drops who did what; export `alert_events` first.
- Losing concurrent writers are refused by the unique event index, which
  EF Core logs as a failed command (parameter values are not logged).
- Notes are free text kept in the database; they are shown to every member of
  the organization, so the UI should say so.
- Alerts are still not pushed over SignalR; the inbox (next) reads the API.
