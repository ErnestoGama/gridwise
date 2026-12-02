# Week 04 progress — Tariffs and costs

| Day | Task | Status | Evidence |
|---|---|---|---|
| D36 | Acceptance cases and ADR | Done | [ADR 0004](../adr/0004-time-of-use-tariffs.md), [acceptance cases](../acceptance/week-04-tariffs-and-costs.md) |
| D37 | Core data schema and migration | Done | `AddTariffs` (`tariffs`, `tariff_periods` with update trigger, `building_tariffs` with composite keys); rollback drops the three tables and the trigger function |
| D38 | API endpoint and validation | Done | `GET/POST …/tariffs`, `GET …/tariffs/{id}`, `GET/POST …/buildings/{id}/tariff-assignments` with coverage, field, currency and date checks; `GET …/buildings/{id}/costs` by period, day and meter (AC-04.11–13) |
| D39 | UI workflow with error states | Not started | |
| D40 | Unit and integration tests | In progress | Time, price, day-mask, coverage, DST lookup and assignment rules; model and migration checks; API tests for reads, roles, validation, conflicts and cross-organization use; cost calculator (DST, local dates, assignment changes, unpriced energy, exact sums, rounding) and cost API tests. 261 tests pass (`dotnet test`, in-memory provider) |
| D41 | Observability and security checks | In progress | Tariff creation logged with IDs and period count only; organization from the route, other organizations' tariffs and buildings reported as missing |
| D42 | Demo, regressions and next risks | Not started | |

## Notes

- The migration was applied to PostgreSQL 17 (without TimescaleDB, so the
  hypertable steps were left out of the script): 17 constraint checks pass,
  including the update trigger and both composite foreign keys; `Down` and a
  second `Up` work; the demo seeder runs twice without duplicates; the
  endpoints answered as expected over HTTP.
- `migrate` and `seed-demo` stop with EF Core's pending-model-changes error
  because of the week-2 `meter_readings (organization_id, meter_id)` index
  drift. To check the seeder the warning was ignored in a scratch copy only;
  the drift itself still needs a decision.
- Seeded tariffs: Harbor Hall (EUR, weekday peak/shoulder/valley), Quarry Works
  (COP flat) and Lantern House (GBP night saver), all from 2026-01-01. Prices
  are illustrative.
