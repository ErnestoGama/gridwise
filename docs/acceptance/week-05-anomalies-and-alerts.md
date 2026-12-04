# Week 05 acceptance cases — Anomalies and alerts

Plan weeks 7–8. Decisions: [ADR 0005](../adr/0005-meter-baselines-in-the-worker.md), [ADR 0006](../adr/0006-deterministic-anomaly-rules.md), [ADR 0007](../adr/0007-alerts-from-anomalies.md).

## Baselines (worker)

| ID | Case | Check |
|---|---|---|
| AC-05.1 | The window ends at `--as-of` (whole UTC hour) and spans 7–90 days; other values are refused before the database is touched | `WindowTests`, CLI exit code 2 |
| AC-05.2 | Every slot of both day types is returned; weekdays and weekends are kept apart | `test_every_slot…`, `test_slots_split…` |
| AC-05.3 | Readings are placed on the building's wall clock across clock changes (repeated hour twice, skipped hour never) | `test_slots_follow…dst`, `test_repeated_hour…` |
| AC-05.4 | Slots with fewer than 3 samples have a count and no statistics; missing intervals are not zero | `test_missing_readings…` |
| AC-05.5 | Spike-flagged readings are excluded and counted | `test_spike_flagged…` |
| AC-05.6 | Median, p10 and p90 are exact; the digest ignores input order and trailing zeros and changes with data, flags or time zone | `StatisticsTests`, `test_digest…` |
| AC-05.7 | Running the job stores one baseline per meter with readings (48 hourly slots), skips meters without readings and leaves other organizations alone | `test_repository.py` on PostgreSQL |
| AC-05.8 | A rerun over unchanged data writes nothing; changed inputs update the same baseline | `test_rerun…`, `test_late_readings…` |
| AC-05.9 | Six concurrent runs store one baseline; the database refuses slots with partial statistics | `test_concurrent_runs…`, `test_database_rejects…` |

## Anomaly rules (worker)

| ID | Case | Check |
|---|---|---|
| AC-05.10 | A reading is high at ≥ 1.25 × p90 and ≥ 1 kW above the median (both inclusive, floor scaled to the interval); idle meters stay quiet | `HighReadingTests` |
| AC-05.11 | An anomaly needs ≥ 2 consecutive high readings and ≥ 30 minutes; one high reading is not an anomaly | `test_a_single_high…`, `test_short_intervals…` |
| AC-05.12 | Missing readings, unknown slots and spike-flagged readings end a run and are counted, never treated as normal | `test_missing_reading…`, `test_unknown_slot…`, `test_spike_flagged…` |
| AC-05.13 | Runs starting 00:00–05:00 local are `overnight_load`, others `high_consumption`; severity high ≥ 3×, medium ≥ 2× the median sum | `test_overnight_run…`, `test_daytime_run…`, `test_severity_bands` |
| AC-05.14 | Local days follow the building's clock: 23/25-hour days, the repeated hour compared twice, midnight skipped by a clock change, runs cut at midnight | `LocalDayTests` |
| AC-05.15 | Weekend days use weekend slots; the baseline must have the meter's interval | `test_weekend_days…`, `test_interval_must_match…` |
| AC-05.16 | The digest ignores order, duplicates and trailing zeros and changes with readings, flags of that day and the baseline | `DigestTests` |
| AC-05.17 | The job stores one evaluation per meter and local day with its counts and anomalies, compared with the latest baseline ended by the day's start; days without one, or without readings, are skipped | `test_overnight_load…`, `test_days_without…` (PostgreSQL) |
| AC-05.18 | A rerun over unchanged data writes nothing; a changed day supersedes anomalies instead of deleting them | `test_rerun…`, `test_changed_day…` |
| AC-05.19 | Six concurrent runs store one evaluation; other organizations are untouched | `test_concurrent_runs…`, `test_organization_scope…` |
| AC-05.20 | The database refuses a baseline of another meter, a second current anomaly with the same start and an anomaly not above its expected energy | `test_database_refuses…`, `AnomalySchemaTests` |

## Alerts

| ID | Case | Check |
|---|---|---|
| AC-05.21 | Every anomaly the job stores raises one open alert in the same transaction; other organizations get none | `test_each_new_anomaly…` (PostgreSQL) |
| AC-05.22 | A rerun over unchanged data raises nothing; six concurrent runs raise one alert | `test_rerun…raises_no_second_alert`, `test_concurrent_runs_raise_one_alert` |
| AC-05.23 | A superseded anomaly resolves its open alert as `superseded`; the alert of an overlapping new anomaly records it in `replaces_alert_id`, each alert replaced at most once, independent of input order | `test_changed_day_resolves…`, `test_alerts.py` |
| AC-05.24 | The database refuses a second alert for an anomaly, an anomaly of another meter, inconsistent status/resolution/time, unknown statuses and self-replacement | `test_database_refuses_inconsistent_alerts`, `AlertSchemaTests` |
| AC-05.25 | The migration raises an open alert for every current anomaly already stored; `Down` and a second `Up` work | `AlertSchemaTests`, Down/re-Up on PostgreSQL 17 |
| AC-05.26 | Members list alerts newest first with building, meter and period, filtered by status, severity, kind, building and meter, paged by cursor | `AlertApiTests` |
| AC-05.27 | The detail shows the period on the clock that defined the day, the ratio to expected, the evaluation's counts, replacement links and an explanation from stored numbers only (24:00 for runs cut at midnight, no ratio when nothing was expected) | `Detail_explains…`, `Explanation_ends…` |
| AC-05.28 | Alerts of other organizations are not found; sign-in is required | `Alerts_of_other_organizations…` |
| AC-05.29 | Unknown filter values, cursors and limits are refused by field | `Invalid_filters_are_refused_by_field` |
