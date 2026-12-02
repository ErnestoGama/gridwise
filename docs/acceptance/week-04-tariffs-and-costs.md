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

**AC-04.11 — Costs follow the building's local days**
- Given Harbor Hall readings at Monday 2026-06-15 08:00, 10:00 and Tuesday
  00:00 Europe/Madrid, and one on Sunday 23:45
- When an analyst asks for costs from 2026-06-15 to 2026-06-16
- Then the Sunday reading is left out, the lines are valley/shoulder/peak, and
  the total is 1.02 EUR (exact 1.0157, rounded once)

**AC-04.12 — Unpriced energy is reported, not free**
- Given a reading before the building's first tariff assignment
- When costs are requested for that day
- Then its energy is listed as unpriced and adds nothing to the cost

**AC-04.13 — Cost access and ranges**
- Operators get `403`, non-members and other organizations' buildings `404`;
  missing, malformed, reversed or longer-than-92-day ranges are `422` on the
  field

**AC-04.14 — Cost report page**
- Given an analyst of Harbor Demo on Harbor Hall's page
- When they open "Energy costs" and pick 2026-06-15 to 2026-06-16
- Then the URL holds the range, the dates read as Madrid local days, and the
  cost, energy, period, day and meter figures are the API's (no rounding in
  the browser); each meter shows stored against expected readings

**AC-04.15 — Ranges are checked before asking**
- Given the cost page
- When the range is reversed or longer than 92 days
- Then the field says why and no request is sent; a link with an invalid
  range opens month to date at the building instead

**AC-04.16 — Unpriced energy and access on the page**
- Given readings before the building's first tariff
- Then the page shows them as unpriced energy, highlighted, and not as cost
- And operators see no cost link and get a role message on a direct link;
  unknown buildings show "Building not found"
