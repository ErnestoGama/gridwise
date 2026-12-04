# 0006. Deterministic anomaly rules

- **Status:** Accepted
- **Date:** 2026-12-04

## Context

The demo ends week 8 by detecting an overnight consumption anomaly and
raising an alert for it. Baselines (ADR 0005) give the typical consumption
per meter, local day type and slot. The rules that compare readings with
them have to be explainable to a facilities manager, reproducible from the
stored data, and honest about missing telemetry. An anomaly is a statement
about consumption, not a diagnosis.

## Decision

1. **Evaluate per meter and local day.** The worker
   (`python -m gridwise_worker anomalies`) takes a building-local date and
   compares that day's readings with the latest baseline of the meter's
   current interval whose window ended by the day's first instant, so a day
   is never judged against a baseline that contains it. Days last 23, 24 or
   25 hours; a day that skips midnight starts at the clock change.
2. **High reading.** At least 1.25 × the slot's p90 *and* at least 1 kW above
   the slot's median on average. The second limit keeps meters that idle
   near zero quiet.
3. **Anomaly.** At least 2 consecutive high readings covering at least 30
   minutes. A missing reading, a reading whose slot has no statistics
   (unknown) or a spike-flagged reading ends the run; none of them is
   counted as normal. Runs end at local midnight.
4. **Kind and severity.** `overnight_load` when the run starts between 00:00
   and 05:00 local time, otherwise `high_consumption`. Severity compares the
   energy with the sum of the slot medians: `high` from 3×, `medium` from
   2×, `low` below. All values are exact decimals; ratios are compared by
   multiplication.
5. **Stored, idempotent, never deleted.** `anomaly_evaluations` holds one row
   per meter, local date and rule version with the counts (expected,
   compared, unknown, excluded) and a SHA-256 digest of the rules, meter
   settings, day, baseline digest, readings and spike flags. A rerun with the
   same digest writes nothing. When the digest changes, anomalies found again
   unchanged stay as they are, the others get `superseded_at` and new ones are
   inserted, so an alert raised from an anomaly keeps pointing at what was
   seen. Evaluations reference their baseline, and anomalies their
   evaluation, through `(organization_id, meter_id, id)`.

## Consequences

- Alerts (next step) can be raised from current anomalies
  (`superseded_at IS NULL`) and explain them with observed, expected
  (sum of medians) and upper (sum of p90) energy.
- The limits are constants of rule version 1. Per-organization sensitivity
  would be rule version 2, stored next to version 1 rather than over it.
- A run crossing midnight shows as two anomalies, one per local day.
- Days without an earlier baseline are skipped and counted, not evaluated
  against nothing.
