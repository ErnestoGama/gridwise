# Week 04 acceptance cases: tariffs and costs

Scope: the time-of-use tariff model from
[ADR 0004](../adr/0004-time-of-use-tariffs.md). Cost calculation and the cost
report follow. Each case is written as Given / When / Then.

## Tariffs

**AC-04.1 — A complete weekly schedule is accepted**
- Given an admin
- When they create a tariff in a supported currency whose periods cover every
  quarter hour of the week exactly once
- Then it is stored and returned with its periods in the order given, days as
  `mon` … `sun`, times as `HH:mm` (`24:00` for the end of the day) and exact
  prices

**AC-04.2 — Gaps and overlaps are refused**
- Given a schedule with an uncovered range or two periods on the same quarter hour
- When it is submitted
- Then the answer is `422` with one readable problem per gap range and per
  overlapping pair under `periods`, and nothing is stored

**AC-04.3 — Field errors point at the period**
- Given periods with unknown days, off-quarter times, an end before the start
  or a price with more than six decimals
- When the tariff is submitted
- Then `422` lists errors under `periods[i].days`, `.start`, `.end`,
  `.ratePerKwh` or `.name`

**AC-04.4 — Names are unique per organization**
- Given a tariff named `Night Saver`
- When another tariff with that name is created in the same organization
- Then the answer is `409 tariff_name_taken`

**AC-04.5 — Prices cannot change**
- Given a stored tariff
- When its periods are updated in the database
- Then the update is rejected; prices change only through a new tariff

## Assignments

**AC-04.6 — Dated assignments**
- Given a building with a tariff from 2026-01-01
- When an admin assigns another tariff from 2026-07-01
- Then both are listed newest first, and the tariff in force on 2026-06-30 is
  the first and on 2026-07-01 the second

**AC-04.7 — One assignment per building and date**
- Given an assignment from 2026-07-01
- When another assignment for the same building and date is created
- Then the answer is `409 tariff_assignment_exists`

**AC-04.8 — No cross-organization or mixed-currency use**
- Given a building priced in EUR
- When an admin assigns a tariff of another organization, or a USD tariff
- Then the answer is `422` on `tariffId` (`Tariff not found.` for the other
  organization's tariff)

**AC-04.9 — Local time decides the price**
- Given the Harbor Hall tariff (peak 10:00–14:00 on weekdays) and Europe/Madrid
- When the period for Monday 2026-03-30 08:00 UTC is looked up
- Then it is `peak` (10:00 CEST), while 2026-03-23 08:00 UTC is `shoulder` (09:00 CET)

**AC-04.10 — Access**
- Given an operator, a manager and an admin of Harbor Demo
- When they use the tariff endpoints
- Then the operator gets `403` on reads, analysts and managers read but get
  `403` on writes, and non-members get `404`
