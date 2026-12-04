# Week 05 acceptance cases — Anomalies and alerts

Plan weeks 7–8. Decisions: [ADR 0005](../adr/0005-meter-baselines-in-the-worker.md).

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
