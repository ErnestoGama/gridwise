# 0007. Alerts raised from anomalies

- **Status:** Accepted
- **Date:** 2026-12-04

## Context

Anomalies (ADR 0006) are facts about consumption, stored per meter and local
day and superseded, never deleted, when a day is evaluated again. Operators
need something to act on: a list of things to look at, which later gets
acknowledged (week 8) and shown in an inbox. Re-evaluations happen whenever
late readings or spike flags change a day, so the same event can be described
by more than one anomaly over time.

## Decision

1. **One alert per anomaly, raised by the worker.** `alerts` has a unique
   `anomaly_id`, and the worker inserts the alert in the transaction that
   inserts the anomaly. There is no separate "raise alerts" job that could
   miss an anomaly or run twice; the evaluation's row lock and the unique
   index keep concurrent runs to one alert. Every severity raises an alert;
   the inbox filters by severity. A minimum severity per organization would
   be a setting added later, not a change to stored alerts.
2. **Superseded anomalies resolve their alert.** When a later evaluation
   supersedes an anomaly, its open alert gets `status = resolved`,
   `resolution = superseded` and `resolved_at`, in the same transaction.
3. **Replacements are linked, not merged.** A new anomaly whose period
   overlaps a superseded one (half-open UTC periods) raises an alert with
   `replaces_alert_id` pointing at the resolved alert. Both sides are paired
   in time order, each alert is replaced at most once (unique index). An alert
   always describes the anomaly it was raised for, so what an operator saw is
   never rewritten.
4. **Same-meter integrity in the database.** Alerts reference their anomaly
   and the replaced alert through `(organization_id, meter_id, id)`; checks
   tie status, resolution and `resolved_at` together.
5. **Read-only API.** `GET …/alerts` (newest first, filters) and
   `GET …/alerts/{id}` (local times in the zone that defined the day, ratio
   to expected, evaluation counts, replacement links and a plain-language
   explanation built only from stored numbers). Every member can read alerts.

## Consequences

- The acknowledgment workflow adds statuses and who/when columns to the same
  table; superseding an acknowledged alert has to be decided then.
- Alerts are not pushed over SignalR yet: the worker is a separate Python
  process. The inbox reads the API; a push path (database notification or a
  call to the API) is a later step.
- The migration raises open alerts for anomalies stored before it, so every
  current anomaly has one; `Down` loses alert history.
