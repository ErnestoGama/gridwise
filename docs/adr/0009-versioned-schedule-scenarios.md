# 0009. Versioned schedule scenarios

- **Status:** Accepted
- **Date:** 2026-12-11

## Context

Facility teams want to ask "what would last week have cost if HVAC started an
hour later, or weekend lighting used half the energy?" before changing a
schedule. GridWise has measured readings, dated time-of-use tariffs and an
exact cost calculator (ADR 0004). The MVP must not control equipment, must
treat missing telemetry as unknown, and every answer has to be reproducible
later, after people have edited the scenario.

## Decision

1. **A scenario is a re-pricing of measured readings.** A scenario belongs to
   one building and names building-local dates (at most 92, like a cost
   report) and up to 10 schedule changes. Each change has a weekly window
   (days, `[start, end)` on quarter hours) and a whole percent:
   - `shift_load` moves that share of each matching reading's energy a number
     of wall-clock minutes later or earlier (non-zero, quarter hours, the
     shifted window stays inside the same day);
   - `reduce_load` removes that share.
   A reading matches when its start, on the building's clock, falls in the
   window. Windows of one version must not overlap, so a reading is touched by
   at most one change and the order of changes never changes the result.
2. **Same calculator for both sides.** The comparison prices the measured
   readings and the scenario's readings with `CostCalculator` and the
   building's assignments, then lines up the periods. Shifted energy is a new
   reading at the shifted time on the same local date; a shifted time inside a
   skipped DST hour starts at the next quarter hour that exists, a repeated
   hour uses its first occurrence. Intervals without readings stay unknown on
   both sides. Energy is split as exact decimals, so a shift keeps the total
   energy to the last digit. Totals and the difference are rounded once, from
   the exact sums.
3. **Immutable versions with a digest.** `scenario_versions` and
   `scenario_changes` are append-only (trigger). Every version stores the
   SHA-256 of a canonical text of its period and changes
   (`gridwise-scenario-v1`); names and notes are not part of it. The
   comparison names the version and digest it used, and older versions stay
   readable and comparable.
4. **Optimistic saves.** `scenarios.latest_version` is an EF Core concurrency
   token. A save sends `baseVersion`; anything but the latest is
   `409 stale_version`, and the unique `(scenario_id, version)` index stops
   two writers outside EF as well. Saving content equal to the latest version
   stores nothing (`200`, `created: false`). Names are unique per building
   (`409 scenario_name_taken`).
5. **Who.** Analysts and above read and save scenarios, as they read costs.
   Operators get 403; other organizations' scenarios and buildings are not
   found. Logs carry IDs, versions and change counts, never names or notes.
6. **Computed on request.** Comparisons are not stored: they use the readings
   and tariffs stored at request time. Late readings or a new tariff
   assignment can change a comparison of the same version; the digest still
   identifies the scenario content exactly.

## Consequences

- No equipment is touched and no forecast is made: a scenario answers "what
  would the measured period have cost", nothing more.
- Load that moves is assumed to change nothing else (no rebound, no comfort
  limits). The comparison lists this and the other assumptions.
- Stored comparison snapshots (with an input digest) can come later if
  reports need to freeze them.

## Alternatives considered

- **Store changes as JSON.** Simpler to write, but the database could not
  check windows, percents and shifts; one row per change keeps the rules in
  `CHECK` constraints shared with the API.
- **Apply overlapping changes in order.** Compounding percentages are hard to
  explain and make the order matter; refusing overlaps is clearer.
- **Shift by elapsed time.** Adding minutes in UTC would move energy across
  the local date on clock-change days; schedules are written in wall-clock
  time.
