# Week 06 progress — Scenarios and AI explanations

| Day | Task | Status | Evidence |
|---|---|---|---|
| D57 | Acceptance cases and ADR | In progress | [ADR 0009](../adr/0009-versioned-schedule-scenarios.md), [acceptance cases](../acceptance/week-06-scenarios-and-ai.md) (scenarios, comparison, schema) |
| D58 | Core data schema and migration | Done | `AddScenarios`: `scenarios` (unique name per building, `latest_version` concurrency token, composite key to the building), append-only `scenario_versions` (period check ≤ 92 days, SHA-256 digest, unique scenario + version, composite key to the scenario) and `scenario_changes` (kind/days/window/percent/shift checks); `Down` drops the tables and trigger function |
| D59 | API endpoint and validation | Done | `POST/GET …/scenarios`, `GET …/scenarios/{id}`, `POST …/scenarios/{id}/versions` (base version, 409 `stale_version`, unchanged → 200), `GET …/versions/{n}`, `GET …/scenarios/{id}/comparison?version=` |
| D60 | UI workflow with error states | Not started | |
| D61 | Unit and integration tests | In progress | 325 xUnit (incl. 18 scenario engine and rule, 5 scenario API and 3 schema tests), 21 live checks on PostgreSQL 17 (8 concurrent same-name creates → one, 10 concurrent saves → one, trigger and check refusals) |
| D62 | Observability and security checks | In progress | Scenario saves log IDs, versions and change counts only; other organizations' buildings and scenarios are not found |
| D63 | Demo, regressions and next risks | Not started | |

## Notes

- `AddScenarios` was applied to PostgreSQL 17 without TimescaleDB through the
  `dotnet ef migrations script` output; `Down` and a second `Up` work. It
  leaves the week-2 `meter_readings` index drift out on purpose.
- Comparisons are computed on request from the readings and tariffs stored at
  that time; the version digest identifies the scenario content, not the
  input data.
