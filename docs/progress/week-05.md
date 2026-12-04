# Week 05 progress — Anomalies and alerts

| Day | Task | Status | Evidence |
|---|---|---|---|
| D43 | Acceptance cases and ADR | In progress | [ADR 0005](../adr/0005-meter-baselines-in-the-worker.md), [ADR 0006](../adr/0006-deterministic-anomaly-rules.md), [ADR 0007](../adr/0007-alerts-from-anomalies.md), [ADR 0008](../adr/0008-alert-acknowledgment-workflow.md), [acceptance cases](../acceptance/week-05-anomalies-and-alerts.md) (baselines, anomaly rules, alerts, acknowledgment) |
| D44 | Core data schema and migration | In progress | `AddMeterBaselines` (`meter_baselines` with composite meter key and unique meter/window end/rule version, `meter_baseline_slots` with statistics check); `AddAnomalies` (`anomaly_evaluations` unique per meter/local date/rule version, `meter_anomalies` with one current anomaly per meter/rule version/start, composite keys to the baseline and evaluation of the same meter); rollback drops the tables and the new baseline alternate key; `AddAlerts` (`alerts`, one per anomaly, composite keys to the anomaly and the replaced alert of the same meter, status/resolution checks, backfill for current anomalies); `AddAlertAcknowledgment` (acknowledged status, operator resolutions with notes, `version`, append-only `alert_events`; `Down` refuses while operator work exists) |
| D45 | API endpoint and validation | In progress | `GET …/alerts` (filters, cursor, 422 by field) and `GET …/alerts/{id}` (local times, ratio, evaluation counts, replacement links, explanation, history); `POST …/alerts/{id}/acknowledge` and `…/resolve` (version checks, 409 `stale_version`/`invalid_transition`, 422 by field) |
| D46 | UI workflow with error states | Done | Alerts inbox `/organizations/:o/alerts` (status tabs, filters in the URL, Show more) and alert page `/organizations/:o/alerts/:id` (explanation, local period, coverage, history, acknowledge/resolve with version, stale-tab reload prompt, not-found and access states); AC-05.37–40 |
| D47 | Unit and integration tests | In progress | 41 worker rule tests (baselines, anomalies, alerts), 21 worker job tests on PostgreSQL 17, 299 xUnit (incl. 25 alert API + 5 alert schema tests), 18 + 21 live API checks on PostgreSQL (incl. 10 concurrent acknowledgments → one), 14 web helper tests, 21 browser checks through Vite against the API on PostgreSQL 17 |
| D48 | Observability and security checks | In progress | Worker logs meter IDs, dates and counts only (incl. alerts raised/resolved); runs can be limited to one organization; anomalies are superseded and alerts resolved, never deleted; alerts of other organizations are not found; alert changes log IDs, change type and version only (notes never) |
| D49 | Demo, regressions and next risks | Not started | |

## Notes

- Baselines are computed by `services/worker` (`python -m gridwise_worker
  baselines`). The migration was applied to PostgreSQL 17 without
  TimescaleDB; `Down` and a second `Up` work, and the worker tests ran against
  it, including six concurrent runs.
- The week-2 `meter_readings (organization_id, meter_id)` index drift is
  still the only pending model change; `migrate` and `seed-demo` still need it
  settled.
- Anomaly rules v1 run as `python -m gridwise_worker anomalies --date
  <local date> [--days N]`. `AddAnomalies` was applied to the same database;
  `Down` and a second `Up` work. The migration leaves the week-2
  `meter_readings` index drift out on purpose (it is still the only pending
  model change).
- Alerts are raised by the anomaly job itself (`AddAlerts`, ADR 0007). The
  migration was applied to the same database; `Down` and a second `Up` work
  and the second `Up` raised an alert for the current anomaly only. The API
  read endpoints were checked against PostgreSQL 17 with the demo
  organizations. Alerts are not pushed over SignalR yet.
- Operators acknowledge and resolve alerts through the API (ADR 0008).
  `AddAlertAcknowledgment` was applied to PostgreSQL 17 on top of `AddAlerts`;
  `Down` refused while an alert was acknowledged, worked once it was not, and
  a second `Up` kept the alert at version 1. Ten concurrent acknowledgments
  from version 1 stored one; a worker run that superseded an acknowledged
  alert made an older tab's resolve fail with `stale_version`.
- The web app has an alerts inbox and an alert page. Checked in Chromium
  through Vite against the API on PostgreSQL 17 with alerts raised by the
  worker: filters, acknowledge, a second tab that went stale (reload prompt),
  resolve with client-side note checks, other organizations, and a 390 px
  screen (the header links now wrap). Notes did not appear in the API log.
