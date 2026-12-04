# gridwise-worker

Background analytics for GridWise. Python 3.11+ and
[psycopg 3](https://www.psycopg.org/psycopg3/). The worker reads what the API
stored and writes derived tables; the schema comes from the API's EF Core
migrations (`services/api/Migrations`), so migrate the database first.

## Baselines

Typical consumption per meter, local day type (weekday/weekend) and slot of the
building's day, over a trailing window: median, p10 and p90 of the stored
readings. Rules are described in
[ADR 0005](../../docs/adr/0005-meter-baselines-in-the-worker.md).

```bash
cd services/worker
python -m pip install -e '.[test]'
export GRIDWISE_DATABASE_URL=postgresql://gridwise:<password>@127.0.0.1:5432/gridwise

python -m gridwise_worker baselines                                   # window of 28 days ending at the current UTC hour
python -m gridwise_worker baselines --as-of 2026-07-01T00:00:00Z --window-days 14
python -m gridwise_worker baselines --organization <organization id>  # one organization only
```

The command prints one JSON line with the window and the counts of baselines
`created`, `updated`, `unchanged` and meters skipped (`skippedNoReadings`,
`skippedUnknownTimeZone`). Logs go to stderr and contain IDs and counts only.
Running it again over the same data changes nothing.

| Table | Contents |
|---|---|
| `meter_baselines` | One row per meter, window end and rule version: time zone, interval, window, expected/used/excluded readings, SHA-256 source digest, `computed_at` |
| `meter_baseline_slots` | Per baseline, day type and local slot start (minutes after midnight): sample count, and `median_kwh`/`p10_kwh`/`p90_kwh` when there are at least 3 samples |

## Tests

```bash
python -m pytest                                                      # rules only
GRIDWISE_TEST_DATABASE_URL=postgresql://… python -m pytest            # plus the job against a migrated database
```

Database tests create their own organizations and delete what they wrote.
