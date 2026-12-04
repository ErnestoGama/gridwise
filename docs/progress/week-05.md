# Week 05 progress — Anomalies and alerts

| Day | Task | Status | Evidence |
|---|---|---|---|
| D43 | Acceptance cases and ADR | In progress | [ADR 0005](../adr/0005-meter-baselines-in-the-worker.md), [ADR 0006](../adr/0006-deterministic-anomaly-rules.md), [ADR 0007](../adr/0007-alerts-from-anomalies.md), [acceptance cases](../acceptance/week-05-anomalies-and-alerts.md) (baselines, anomaly rules, alerts) |
| D44 | Core data schema and migration | In progress | `AddMeterBaselines` (`meter_baselines` with composite meter key and unique meter/window end/rule version, `meter_baseline_slots` with statistics check); `AddAnomalies` (`anomaly_evaluations` unique per meter/local date/rule version, `meter_anomalies` with one current anomaly per meter/rule version/start, composite keys to the baseline and evaluation of the same meter); rollback drops the tables and the new baseline alternate key; `AddAlerts` (`alerts`, one per anomaly, composite keys to the anomaly and the replaced alert of the same meter, status/resolution checks, backfill for current anomalies) |
| D45 | API endpoint and validation | In progress | `GET …/alerts` (filters, cursor, 422 by field) and `GET …/alerts/{id}` (local times, ratio, evaluation counts, replacement links, explanation) |
| D46 | UI workflow with error states | Not started | |
| D47 | Unit and integration tests | In progress | 41 worker rule tests (baselines, anomalies, alerts), 18 worker job tests on PostgreSQL 17, 283 xUnit (incl. 11 alert API + 3 alert schema tests), 18 live API checks on PostgreSQL |
| D48 | Observability and security checks | In progress | Worker logs meter IDs, dates and counts only (incl. alerts raised/resolved); runs can be limited to one organization; anomalies are superseded and alerts resolved, never deleted; alerts of other organizations are not found |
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
