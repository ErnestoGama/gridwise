# Week 06 progress — Scenarios and AI explanations

| Day | Task | Status | Evidence |
|---|---|---|---|
| D57 | Acceptance cases and ADR | In progress | [ADR 0009](../adr/0009-versioned-schedule-scenarios.md), [acceptance cases](../acceptance/week-06-scenarios-and-ai.md) (scenarios, comparison, schema) |
| D58 | Core data schema and migration | Done | `AddScenarios`: `scenarios` (unique name per building, `latest_version` concurrency token, composite key to the building), append-only `scenario_versions` (period check ≤ 92 days, SHA-256 digest, unique scenario + version, composite key to the scenario) and `scenario_changes` (kind/days/window/percent/shift checks); `Down` drops the tables and trigger function |
| D59 | API endpoint and validation | Done | `POST/GET …/scenarios`, `GET …/scenarios/{id}`, `POST …/scenarios/{id}/versions` (base version, 409 `stale_version`, unchanged → 200), `GET …/versions/{n}`, `GET …/scenarios/{id}/comparison?version=` |
| D60 | UI workflow with error states | Done | Vue `/organizations/:o/buildings/:b/scenarios` (list, new scenario) and `/organizations/:o/scenarios/:id` (versions, comparison, new version with `baseVersion`, stale reload); browser checks mirror the API rules; AC-06.18–22 |
| D61 | Unit and integration tests | Done | 394 xUnit (69 for explanations, 43 of them for refused replies and look-alike evidence; AC-06.33–36; removing the energy check fails 7), 351 xUnit (26 for explanations), 22 live explanation checks on PostgreSQL 17 (8 concurrent first requests → one draft, trigger/CHECK/FK refusals); earlier: 325 xUnit (incl. 18 scenario engine and rule, 5 scenario API and 3 schema tests), 21 live checks on PostgreSQL 17 (8 concurrent same-name creates → one, 10 concurrent saves → one, trigger and check refusals), 19 Vitest for the scenario form and wording, 27 browser checks through Vite against the API |
| D62 | Observability and security checks | In progress | Scenario saves log IDs, versions and change counts only; other organizations' buildings and scenarios are not found |
| D63 | Demo, regressions and next risks | Not started | |
| D64 | AI explanation: acceptance cases and ADR | Done | [ADR 0010](../adr/0010-alert-explanations-with-evidence-checks.md), AC-06.23–32 |
| D65 | AI explanation: schema and migration | Done | `AddAlertExplanations`: append-only `alert_explanations` (evidence jsonb + SHA-256, model/version/prompt version, tokens, composite key to the alert of the same meter, unique per alert + evidence + model + prompt); `Down` drops the table and trigger function |
| D66 | AI explanation: API and validation | Done | `POST/GET …/alerts/{id}/explanations`, `GET …/explanations/{id}`; evidence builder, mock model adapter, `ExplanationChecker` (shape, citations, numbers from cited evidence); 502 `model_output_invalid`, 503 `model_unavailable`, 429 `budget_exceeded` |

## Notes

- `AddScenarios` was applied to PostgreSQL 17 without TimescaleDB through the
  `dotnet ef migrations script` output; `Down` and a second `Up` work. It
  leaves the week-2 `meter_readings` index drift out on purpose.
- Comparisons are computed on request from the readings and tariffs stored at
  that time; the version digest identifies the scenario content, not the
  input data.
- Number fields in the scenario form are text inputs: Vue's `v-model` turns
  `type="number"` values into numbers, and the checks compare the typed text
  with the API's rules.
- Explanations were checked on PostgreSQL 17 through a Release API with the
  mock model: evidence comes from the alert's own readings and the weekday
  baseline slots of the Madrid clock, and the same evidence returns the stored
  draft. `AddAlertExplanations` leaves the week-2 index drift out as well.
- The checker now reads what a number is for: `kWh` amounts against cited
  energy values, clock times against cited times, no negative numbers. Before,
  any digit in a cited time (`03:00`) could stand in for an energy amount.
- Replies the checker refuses are not counted against the daily token budget
  (only stored drafts are); a model that keeps answering badly is limited only
  by the per-request flow for now.
- Review of drafts and a web screen are not built yet.
