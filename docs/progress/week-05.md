# Week 05 progress — Anomalies and alerts

| Day | Task | Status | Evidence |
|---|---|---|---|
| D43 | Acceptance cases and ADR | In progress | [ADR 0005](../adr/0005-meter-baselines-in-the-worker.md), [acceptance cases](../acceptance/week-05-anomalies-and-alerts.md) (baselines) |
| D44 | Core data schema and migration | In progress | `AddMeterBaselines` (`meter_baselines` with composite meter key and unique meter/window end/rule version, `meter_baseline_slots` with statistics check); rollback drops both tables |
| D45 | API endpoint and validation | Not started | |
| D46 | UI workflow with error states | Not started | |
| D47 | Unit and integration tests | In progress | 14 worker rule tests, 6 worker tests on PostgreSQL 17, 4 API model/migration tests (265 xUnit pass) |
| D48 | Observability and security checks | In progress | Worker logs meter IDs and counts only; runs can be limited to one organization |
| D49 | Demo, regressions and next risks | Not started | |

## Notes

- Baselines are computed by `services/worker` (`python -m gridwise_worker
  baselines`). The migration was applied to PostgreSQL 17 without
  TimescaleDB; `Down` and a second `Up` work, and the worker tests ran against
  it, including six concurrent runs.
- The week-2 `meter_readings (organization_id, meter_id)` index drift is
  still the only pending model change; `migrate` and `seed-demo` still need it
  settled.
