# Week 06 acceptance cases — Scenarios and AI explanations

Plan weeks 9–10. Decisions: [ADR 0009](../adr/0009-versioned-schedule-scenarios.md).

## Versioned scenarios (API)

| ID | Case | Check |
|---|---|---|
| AC-06.1 | An analyst creates a scenario for a building of their organization with local dates (≤ 92 days) and 1–10 changes; the response is version 1 with its digest, changes in API form (day names, `HH:mm`, shift) and who saved it; the name is trimmed | `Analysts_save_a_scenario…` |
| AC-06.2 | Missing fields, dates out of range or over 92 days, unknown kinds, repeated days, off-quarter times, percent outside 1–100, a shift that is zero, not on quarter hours or leaves the day, a shift on `reduce_load` and a building of another organization are refused by field (`changes[i].field`) | `Invalid_scenarios_are_refused…`, `Change_rules_name_the_failing_field` |
| AC-06.3 | Windows of the same version that share a day and a quarter hour are refused; touching windows are allowed | `Windows_overlap_only_when…`, overlap case in the API test |
| AC-06.4 | Names are unique per building (`409 scenario_name_taken`), also under concurrent creates | API test, 8 concurrent creates on PostgreSQL 17 → one 201 |
| AC-06.5 | A save names its base version: the latest stores version N + 1, an older one is `409 stale_version`, content equal to the latest stores nothing (`200`, `created: false`); concurrent saves from one version store exactly one | `Each_save_is_a_new_version…`, 10 concurrent saves on PostgreSQL 17 → one 201 |
| AC-06.6 | Every version stays readable; the digest covers period and changes in order (not names or notes) | `Each_save…`, `The_digest_covers…` |
| AC-06.7 | Operators get 403, non-members and other organizations' scenarios 404, anonymous callers 401 | `Operators_and_outsiders…` |
| AC-06.8 | The list is newest first, filters by building and pages with a cursor; a bad cursor is 422 | `Scenarios_are_listed…` |

## Comparison (API)

| ID | Case | Check |
|---|---|---|
| AC-06.9 | The comparison prices measured and scenario readings with the building's tariffs over the version's local dates: totals, difference (rounded from the exact difference), periods side by side and what each change matched, moved and removed | `Analysts_save_a_scenario…` (2.16 → 1.49 EUR), live check on PostgreSQL 17 |
| AC-06.10 | Shifting keeps total energy exactly, prices the moved share at its new time and leaves the window end exclusive | `Shifting_moves_the_exact_share…`, `Shifted_energy_is_priced…`, `The_window_end_is_exclusive` |
| AC-06.11 | Shifts follow the building's clock: into a skipped hour → next existing quarter hour, into a repeated hour → first occurrence | `A_shift_into_the_skipped…`, `A_shift_into_the_repeated…` |
| AC-06.12 | Missing readings stay missing: only measured readings are counted (`measuredReadings`) and changed | `Reducing_removes_the_share…` |
| AC-06.13 | `?version=` compares an older version with its own digest; unknown versions are 404 | `Each_save…` |

## Schema

| ID | Case | Check |
|---|---|---|
| AC-06.14 | Versions belong to a scenario of the same organization (composite key); scenarios to a building of the same organization | `ScenarioSchemaTests`, FK refusal on PostgreSQL 17 |
| AC-06.15 | The database refuses invalid changes (kind, days, window, percent, shift shape) and periods over 92 days with the same rules as the API | `Change_checks_use_the_shared_rules`, 7 refusals on PostgreSQL 17 |
| AC-06.16 | Versions and changes are append-only; `Down` drops the tables and the trigger function and a second `Up` works | `Migration_matches_the_model…`, Down/re-Up on PostgreSQL 17 |
| AC-06.17 | Logs name scenario IDs, versions and change counts only — never names or notes | live log check |

## Web app

| ID | Case | Check |
|---|---|---|
| AC-06.18 | Analysts and above reach `/organizations/:o/buildings/:b/scenarios` from the building page; the list is newest first with Show more; operators get a role notice and no link | browser checks `scen_ui.cjs` |
| AC-06.19 | A new scenario is checked in the browser with the API's rules and messages (name, period ≤ 92 days, 1–10 changes, quarter-hour windows, percent 1–100, shift inside the day, no overlaps on a shared day, note ≤ 500) before any request; API 422 field errors land on the same inputs; 409 `scenario_name_taken` marks the name | `editor.test.ts`, browser checks |
| AC-06.20 | `/organizations/:o/scenarios/:id?version=n` shows the version's changes in words and its comparison: measured and scenario cost, difference with its share, energy change, periods side by side, what each change matched/moved/removed, assumptions and the content digest; an unknown `version` falls back to the latest | `editor.test.ts`, browser checks |
| AC-06.21 | Editing starts from the shown version and saves with the latest version loaded as `baseVersion`; identical content reports that nothing was saved; 409 `stale_version` keeps the draft and offers a reload, after which the save succeeds | browser checks |
| AC-06.22 | Unknown or foreign scenarios show "Scenario not found"; the pages fit a 390 px screen | browser checks |

