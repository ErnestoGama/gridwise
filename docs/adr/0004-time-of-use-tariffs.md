# 0004. Time-of-use tariffs

- **Status:** Accepted
- **Date:** 2026-12-01

## Context

Week 6 adds energy costs. Building managers pay time-of-use prices: the price
per kWh depends on the local day of the week and time of day (peak, shoulder,
valley), and suppliers change prices once or twice a year. Readings are stored
in UTC per meter interval; buildings carry an IANA time zone.

Costs must be reproducible: a report for March must give the same amount next
year, after prices changed. Money must never pass through floating point.

## Decision

1. **A tariff is a currency plus weekly periods.** Each period has a name, a
   set of days (`mon` … `sun`), a building-local range `[start, end)` in
   `HH:mm` and a price per kWh. Boundaries fall on quarter hours (`end` may be
   `24:00`); a band that runs past midnight is entered as two periods.
2. **Every quarter hour of the week has exactly one period.** The API refuses
   schedules with gaps or overlaps and lists each problem (`Monday
   07:00–08:00 has no period.`, `Periods 0 and 2 overlap on Monday at 18:00.`),
   so a cost calculation never meets an unpriced interval or two prices.
3. **Exact prices.** `numeric(12,6)` in PostgreSQL and `decimal` in .NET and
   JSON, between 0 and 1000 with at most six decimals; ten supported ISO 4217
   currencies, with their minor-unit digits kept for rounding costs later.
4. **Tariffs are immutable.** There is no update endpoint and a trigger
   rejects `UPDATE` on `tariff_periods`. A price change is a new tariff.
5. **Buildings use tariffs through dated assignments.** `building_tariffs`
   says which tariff applies from a building-local date; the latest assignment
   on or before a day is in force. Assignments reference the building and the
   tariff through `(organization_id, id)` keys, so cross-organization use is
   impossible in the database, and one building keeps one currency so its
   costs can be summed.
6. **Local wall-clock time decides the period.** An interval is priced by the
   period at its start, read in the building's time zone. On the autumn DST
   change the repeated local hour is priced twice (it was consumed twice), and
   the skipped spring hour has no readings to price.
7. **Access.** Analysts and above read tariffs and assignments; only admins
   create tariffs or assign them. A tariff or building of another organization
   is reported like a missing one.

## Consequences

- Correcting a mistyped price means a new tariff and a new assignment from
  the same date is refused (`409`); the wrong tariff's assignment has to be
  replaced from a later date or removed by an admin in the database. An
  explicit "replace assignment" flow can follow if this happens in practice.
- Intervals longer than a period (60-minute meters across a 15-minute
  boundary) are priced by their start; the demo tariffs only change on whole
  hours, so this does not affect them.
- Demand charges, standing charges and taxes are out of scope for now.
