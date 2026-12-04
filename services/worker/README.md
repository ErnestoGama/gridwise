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

## Anomalies

Compares each local day of a meter with the latest baseline whose window
ended before that day started: runs of at least 2 consecutive readings
(30 minutes or more) that are ≥ 1.25 × the slot's p90 and ≥ 1 kW above its
median. Runs starting between 00:00 and 05:00 local time are
`overnight_load`, others `high_consumption`; severity is `high` from 3× the
median energy, `medium` from 2×. Missing readings, slots without statistics
and spike-flagged readings end a run and are counted, never treated as
normal. Rules are described in
[ADR 0006](../../docs/adr/0006-deterministic-anomaly-rules.md).

```bash
python -m gridwise_worker baselines --as-of 2026-06-30T22:00:00Z     # baseline ending when 1 July starts in Madrid
python -m gridwise_worker anomalies --date 2026-07-01                 # one local date, on each building's clock
python -m gridwise_worker anomalies --date 2026-07-01 --days 7 --organization <organization id>
```

Without `--date` the job evaluates yesterday (UTC date). It prints one JSON
line with evaluations `created`, `updated`, `unchanged`, `anomaliesRaised`,
`anomaliesSuperseded` and skipped days (`skippedNoBaseline`,
`skippedNoReadings`, `skippedUnknownTimeZone`).

| Table | Contents |
|---|---|
| `anomaly_evaluations` | One row per meter, local date and rule version: baseline used, UTC day bounds, expected/compared/unknown/excluded readings, anomaly count, SHA-256 source digest |
| `meter_anomalies` | Kind, severity, UTC start/end, reading count, observed / expected (sum of medians) / upper (sum of p90) kWh; `superseded_at` when a later evaluation of the day replaced it |

An anomaly means the meter drew more than usual for that time of day; it
does not prove an equipment fault.

## Alerts

Every anomaly the job inserts raises an open alert in the same transaction,
so an anomaly is never stored without its alert and concurrent runs raise it
once. When a changed day supersedes an anomaly, its open or acknowledged
alert is resolved as `superseded` (next `version`, one `alert_events` row,
the acknowledgment kept; alerts an operator resolved are left alone); the
alert raised for a new anomaly that overlaps it in time records it in
`replaces_alert_id` (each alert is replaced at most once).
The job's JSON line adds `alertsRaised` and `alertsResolved`. Rules are in
[ADR 0007](../../docs/adr/0007-alerts-from-anomalies.md).

| Table | Contents |
|---|---|
| `alerts` | One row per anomaly: status `open`/`resolved`, resolution, `raised_at`, `resolved_at`, `replaces_alert_id` |

## Tests

```bash
python -m pytest                                                      # rules only (baselines, anomalies, alerts)
GRIDWISE_TEST_DATABASE_URL=postgresql://… python -m pytest            # plus both jobs against a migrated database
```

Database tests create their own organizations and delete what they wrote.
