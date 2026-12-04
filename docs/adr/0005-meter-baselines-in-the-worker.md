# 0005. Meter baselines in the worker

- **Status:** Accepted
- **Date:** 2026-12-04

## Context

Weeks 7–8 add anomaly detection and alerts. An overnight load is only
abnormal compared with what the meter usually draws at that time, so the
anomaly rules need a baseline per meter. Computing one reads weeks of
readings per meter; it does not belong in a request, and the plan reserves
slow analytics for the Python worker (`services/worker`). Readings are in UTC,
buildings have an IANA time zone, and missing telemetry must stay unknown.

## Decision

1. **Per meter, local day type and slot.** For a trailing window (default 28
   days, 7–90 allowed, ending on a whole UTC hour) the worker groups stored
   readings by weekday/weekend and slot start on the building's wall clock.
   On the day clocks go back, the repeated hour gives its slots two samples;
   a skipped hour gives none.
2. **Robust, exact statistics.** Median (mean of the two middle values for an
   even count, four decimals) plus nearest-rank p10 and p90, all `decimal` /
   `numeric(13,4)`. A slot needs at least 3 samples; below that it keeps its
   count and has no statistics. Missing intervals are never filled with zero.
3. **Spikes are excluded.** Readings flagged as spikes (ADR 0002) are left out
   and counted in `excluded_readings`, so one bad reading cannot move the
   typical value.
4. **The API owns the schema.** `meter_baselines` and `meter_baseline_slots`
   come from an EF Core migration like every other table; the worker only
   reads and writes rows. Baselines reference meters through
   `(organization_id, id)`, so a baseline cannot point at another
   organization's meter.
5. **Idempotent and versioned.** One baseline per meter, window end and rule
   version (unique index). A SHA-256 source digest covers the rules, meter
   settings, window and every reading used or excluded: a rerun over the same
   data writes nothing; late readings or new flags update the same row and
   replace its slots in one transaction. Concurrent workers meet on the unique
   index; the loser locks the stored row and compares digests.

## Consequences

- Anomaly rules (next step) can compare a reading with the median and p90 of
  its slot and say "unknown" when the slot has too few samples.
- Holidays count as weekdays; a holiday calendar is a later rule version.
- A meter whose building moves to another time zone gets a new digest and
  its baseline is recomputed on the next run.
- The worker runs as a command (`python -m gridwise_worker baselines`); a
  schedule and a queue trigger come with the alert work.
