# Week 06 acceptance cases — Scenarios and AI explanations

Plan weeks 9–10. Decisions: [ADR 0009](../adr/0009-versioned-schedule-scenarios.md),
[ADR 0010](../adr/0010-alert-explanations-with-evidence-checks.md).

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

## AI explanations of alerts

| ID | Case | Check |
|---|---|---|
| AC-06.23 | Evidence is built from stored numbers only and numbered E1 (anomaly), E2 (coverage), then one item per reading of the anomaly with its baseline slot; slots without statistics are `unknown`; the same facts give the same JSON and digest; at most 96 readings, the rest counted | `Evidence_is_numbered…`, `Long_anomalies_keep…` |
| AC-06.24 | The mock model is deterministic and its reply passes the checks | `The_mock_model_writes…` |
| AC-06.25 | Every number in a point appears in the evidence it cites, and every number in the summary in evidence cited by some point | `Numbers_must_come_from…` |
| AC-06.26 | Replies that are not exactly `{summary, points[{text, evidence}]}`, cite unknown or repeated IDs, have no citation, extra or duplicate fields, links, invisible characters, non-ASCII digits or exceed the limits are refused with a code and path | `Malformed_replies_are_refused…`, `Size_limits_are_enforced` |
| AC-06.27 | An operator asks for an explanation of an alert: `201` draft with summary, cited points, the evidence, digest, model, prompt version, who asked and the caveat; the readings are the anomaly's own, matched to slots on the building's clock | `Operators_get_a_cited_draft…`, live check on PostgreSQL 17 |
| AC-06.28 | The same evidence, model and prompt return the stored draft (`200`, `created: false`) without a second model call, also for 8 concurrent first requests (one row) | `Operators_get_a_cited_draft…`, live check |
| AC-06.29 | Other organizations' alerts are `404`, anonymous callers `401` | `Outsiders_and_other_organizations…`, live check |
| AC-06.30 | A switched-off or failing model is `503 model_unavailable`; a refused reply is `502 model_output_invalid` with the issue codes; neither stores anything | `A_switched_off…`, `Output_citing_unknown_evidence…` |
| AC-06.31 | Changed evidence asks the model again until the organization's daily token budget is used, then `429 budget_exceeded` | `New_evidence_asks_the_model_again…` |
| AC-06.32 | Drafts belong to an alert of the same meter and organization, are append-only and checked by the database (status, digest, tokens, JSON shapes); `Down` drops the table and trigger function and a second `Up` works; logs carry IDs, model, token counts and issue codes, never the explanation text | `ExplanationSchemaTests`, live checks on PostgreSQL 17 |
| AC-06.33 | Only the exact IDs of the alert's evidence count as citations: other case, padding, leading zeros, `E0`, one past the last item, joined IDs, full-width letters, empty strings are `unknown_evidence`; numbers, `null` or objects in the list and a citation that is not a list are `wrong_type` | `ExplanationAdversarialTests.Only_the_exact_ids…`, `Citations_must_be_a_list` |
| AC-06.34 | A number followed by `kWh` must equal a cited energy value (an `unknown` slot is not zero; counts and dates are not energy), a clock time must equal a cited time (`1:00` = `01:00`), negative numbers are refused; points and summary alike; numbers used for what they are still pass | `Numbers_that_change_meaning…`, `Numbers_used_for_what…`, `The_summary_follows…` |
| AC-06.35 | Every bad point is reported (path order) and nothing of the reply is kept; text around the JSON, code fences, trailing commas, nesting deeper than 8, empty output or a bare string are refused whole; the mock reply passes for 1–120 readings with unknown slots and a run cut at midnight | `Every_bad_point…`, `Output_that_is_not_one_plain_JSON_object…`, `The_mock_reply_passes…` |
| AC-06.36 | Through the API, unknown or look-alike citations, an unknown slot called zero, smuggled fields and plain prose are `502 model_output_invalid` with the issue; nothing is stored or listed; the log has the issue codes and never the reply | `Refused_replies_are_502…` |
