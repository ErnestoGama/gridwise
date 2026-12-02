# Week 04 progress — Tariffs and costs

| Day | Task | Status | Evidence |
|---|---|---|---|
| D36 | Acceptance cases and ADR | Done | [ADR 0004](../adr/0004-time-of-use-tariffs.md), [acceptance cases](../acceptance/week-04-tariffs-and-costs.md) |
| D37 | Core data schema and migration | Done | `AddTariffs` (`tariffs`, `tariff_periods` with update trigger, `building_tariffs` with composite keys); rollback drops the three tables and the trigger function |
| D38 | API endpoint and validation | Done | `GET/POST …/tariffs`, `GET …/tariffs/{id}`, `GET/POST …/buildings/{id}/tariff-assignments` with coverage, field, currency and date checks; `GET …/buildings/{id}/costs` by period, day and meter (AC-04.11–13) |
| D39 | UI workflow with error states | Done | Vue `/organizations/:o/buildings/:b/costs`: building-local date range in the URL (month to date by default, presets, checks mirrored from the API before any request), totals, unpriced energy, lines by period, day and meter with reading coverage; not found, role, validation and retry states (AC-04.14–16) |
| D40 | Unit and integration tests | In progress | Time, price, day-mask, coverage, DST lookup and assignment rules; model and migration checks; API tests for reads, roles, validation, conflicts and cross-organization use; cost calculator (DST, local dates, assignment changes, unpriced energy, exact sums, rounding) and cost API tests. 261 tests pass (`dotnet test`, in-memory provider). Web: 14 Vitest cases for the report helpers (local today, presets, range rules, URL fallback, shares, coverage, money and rate formatting); 25 browser checks of the cost page against the API on PostgreSQL |
| D41 | Observability and security checks | In progress | Tariff creation logged with IDs and period count only; organization from the route, other organizations' tariffs and buildings reported as missing |
| D42 | Demo, regressions and next risks | Done | Cost page checked in Chromium against the API on PostgreSQL 17 with Harbor Hall readings (15–16 June 2026 and 31 December 2025); see the notes and next risks below |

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

- The cost page was run against the API on PostgreSQL 17 with the demo seed
  and 480 readings for Harbor Hall: 15–16 June 2026 totals €63.29 for
  403.2 kWh (peak €36.49, shoulder €18.92, valley €7.88), matching the API;
  31 December 2025 falls before the first tariff and shows 235.2 kWh as
  unpriced with a cost of €0.00. Analysts reach the page from the building
  page; operators get no link and a role message on a direct link.
- The page never estimates missing readings: it shows each meter's stored
  readings against the readings its interval allows, so gaps are visible
  next to the cost.

## Next

- Settle the `meter_readings (organization_id, meter_id)` index drift so
  `migrate` and `seed-demo` run without suppressing EF Core's warning.
- Apply the migrations to TimescaleDB and run the cost report on the
  Compose stack.
- Costs are computed per request from raw readings (at most 92 days). Larger
  ranges or many buildings will need daily aggregates (continuous aggregates)
  before reports grow.
- Week 5: baselines, anomaly rules and alerts.
