# Week 05 progress — Anomalies and alerts

| Day | Task | Status | Evidence |
|---|---|---|---|
| D43 | Acceptance cases and ADR | In progress | [ADR 0005](../adr/0005-meter-baselines-in-the-worker.md), [ADR 0006](../adr/0006-deterministic-anomaly-rules.md), [acceptance cases](../acceptance/week-05-anomalies-and-alerts.md) (baselines, anomaly rules) |
| D44 | Core data schema and migration | In progress | `AddMeterBaselines` (`meter_baselines` with composite meter key and unique meter/window end/rule version, `meter_baseline_slots` with statistics check); `AddAnomalies` (`anomaly_evaluations` unique per meter/local date/rule version, `meter_anomalies` with one current anomaly per meter/rule version/start, composite keys to the baseline and evaluation of the same meter); rollback drops the tables and the new baseline alternate key |
| D45 | API endpoint and validation | Not started | |
| D46 | UI workflow with error states | Not started | |
| D47 | Unit and integration tests | In progress | 35 worker rule tests (baselines + anomalies), 13 worker job tests on PostgreSQL 17, 8 API model/migration tests (269 xUnit pass) |
| D48 | Observability and security checks | In progress | Worker logs meter IDs, dates and counts only; runs can be limited to one organization; anomalies are superseded, never deleted |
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
