# GridWise API

ASP.NET Core (.NET 9) API with EF Core on PostgreSQL. It is the only writer of
domain data (see [ADR 0001](../../docs/adr/0001-vue-dotnet-stack-and-meter-generator.md)).

## Configuration

| Setting | Example |
|---|---|
| `ConnectionStrings__Postgres` | `Host=localhost;Port=5432;Database=gridwise;Username=gridwise;Password=<from .env>` |
| `ConnectionStrings__Redis` | `localhost:6379` |
| `GRIDWISE_DEMO_PASSWORD` | Only for `seed-demo`; at least 12 characters |
| `Ai__ExplanationModel` | `mock` (default, deterministic, offline) or `off` |
| `Ai__DailyTokenBudget` | Explanation tokens per organization and UTC day; default `20000`, `0` = no limit |

## Commands

```bash
dotnet run -- migrate      # apply EF Core migrations
dotnet run -- seed-demo    # apply migrations, then add the demo organizations and users
dotnet run                 # start the API on http://localhost:5080
dotnet test ../../tests/GridWise.Api.Tests
```

`seed-demo` is idempotent. It creates two fictional organizations, one user
per role (all with the password from `GRIDWISE_DEMO_PASSWORD`) and three
buildings with a `main` and an `hvac` meter each:

| User | `harbor-demo` | `lantern-estates` |
|---|---|---|
| `operator@gridwise.test` | operator | — |
| `analyst@gridwise.test` | analyst | — |
| `manager@gridwise.test` | manager | — |
| `admin@gridwise.test` | admin | admin |

| Organization | Building | Time zone | Meters |
|---|---|---|---|
| `harbor-demo` | Harbor Hall | `Europe/Madrid` | `GW-HH-MAIN-01`, `GW-HH-HVAC-01` |
| `harbor-demo` | Quarry Works | `America/Bogota` | `GW-QW-MAIN-01`, `GW-QW-HVAC-01` |
| `lantern-estates` | Lantern House | `Europe/London` | `GW-LH-MAIN-01`, `GW-LH-HVAC-01` |

## Identity and organizations

Roles are ordered `operator < analyst < manager < admin`; each role can do
everything the lower ones can. A user only sees organizations they are a member
of, and the organization always comes from the route, never from the body.

| Method | Route | Result |
|---|---|---|
| `POST` | `/v1/auth/login` | `{ email, password }` → `200` profile + `gridwise.session` cookie; `401 invalid_credentials`; `422 validation_failed` |
| `POST` | `/v1/auth/logout` | `204`, clears the session |
| `GET` | `/v1/me` | Profile and memberships (`organizationId`, `organizationName`, `organizationSlug`, `role`) |
| `GET` | `/v1/organizations/{id}` | `200` with the caller's role, or `404` if the caller is not a member |
| `GET` | `/health` | Database and Redis status |

Security notes:

- Passwords are hashed with ASP.NET Core Identity's `PasswordHasher` (PBKDF2).
  Unknown emails, wrong passwords and locked accounts get the same `401`.
- Five failed sign-ins in a row lock the account for 15 minutes.
- The session cookie is `HttpOnly`, `SameSite=Strict` and, outside
  development, `Secure`. Unauthenticated API calls get `401` JSON, never a
  redirect.
- Sign-in failures are logged without the email address.

## Buildings and meters

Every member can read the registry; only admins can add buildings and meters.
Routes are relative to `/v1/organizations/{organizationId}`; a caller who is
not a member gets `404` for all of them, a member whose role is too low `403`.

| Method | Route | Result |
|---|---|---|
| `GET` | `/buildings?limit=&cursor=` | Page of buildings in name order, each with `meterCount` |
| `POST` | `/buildings` | `{ name, timeZone, floorAreaM2? }` → `201`; `409 building_name_taken`; `422` |
| `GET` | `/buildings/{id}` | Building with its meters, or `404` |
| `GET` | `/meters?buildingId=&limit=&cursor=` | Page of meters in serial order |
| `POST` | `/meters` | `{ buildingId, serial, kind, intervalMinutes? }` → `201`; `409 meter_serial_taken`; `422` |
| `GET` | `/meters/{id}` | One meter, or `404` |

Rules (each one is also a database constraint):

- Building names are unique within an organization; `timeZone` must be an
  IANA ID such as `Europe/Madrid` (Windows IDs are rejected); floor area is
  optional, 1 to 2,000,000 m².
- Serials are trimmed and uppercased, 3–40 letters, digits or hyphens, and
  unique within an organization (two organizations may reuse a serial).
- `kind` is one of `main`, `hvac`, `lighting`, `plug`, `process`;
  `intervalMinutes` one of 5, 10, 15, 30, 60 (default 15).
- A meter's `buildingId` must belong to the same organization. The API answers
  `422` with `fields.buildingId` otherwise, and the composite foreign key
  `(organization_id, building_id)` blocks it in the database too.
- Pages hold up to `limit` items (1–100, default 50). Pass the opaque
  `nextCursor` back as `cursor`; it is `null` on the last page.

## Telemetry ingestion

`POST /v1/organizations/{organizationId}/telemetry/batches` (admin only) stores
interval readings for any meters of the organization in the route:

```json
{ "readings": [ { "meterId": "…", "sequence": 4812, "readingStart": "2026-03-29T00:15:00Z", "energyKwh": 12.375 } ] }
```

| Result | When |
|---|---|
| `200` `{ batchId, received, inserted, duplicates, conflicts[], receivedAt }` | The batch was valid; new readings were stored and the batch was recorded |
| `200` + `Idempotent-Replayed: true` | Retry with an `Idempotency-Key` already used for the same readings; the original result is returned and nothing is stored |
| `409 idempotency_key_reused` | The `Idempotency-Key` was already used for different readings |
| `422 validation_failed` | Any reading is invalid; `fields` uses keys like `readings[3].energyKwh` (at most 50) and nothing is stored; a malformed key is reported as `idempotencyKey` |
| `404` / `403` / `401` | Not a member / role below admin / not signed in |

Rules:

- 1 to 1,000 readings per batch; the body is limited to 512 KB.
- `meterId` must be a meter of the route organization; another tenant's meter
  is reported as `Meter not found.`
- `readingStart` may carry any offset and is stored in UTC. It must fall on the
  meter's interval boundary, and the interval must have ended (5 minutes of
  clock skew allowed).
- `energyKwh` is 0 to 999,999,999.999 with at most three decimals; `sequence`
  is an integer `>= 0`.
- Readings are immutable and deduplicated by meter and sequence. Resending an
  identical reading counts as a duplicate, so retrying a batch is safe. A
  reading that reuses a stored sequence with another start or energy
  (`sequence_reused`), or takes a stored interval with another sequence
  (`interval_taken`), is listed in `conflicts` with its index and not stored;
  the rest of the batch still is. Within one batch the first reading wins.
- Concurrent batches for the same meter are serialized with a per-meter
  advisory lock inside the insert transaction, because a hypertable cannot
  have a unique `(meter_id, sequence)` constraint without the time column.
- `Idempotency-Key` (optional header) is 1–64 letters, digits or `. _ : -`,
  unique per organization. Readings are compared by a SHA-256 fingerprint of
  the normalized readings, so the same instants with another offset or `12.50`
  instead of `12.5` still count as the same batch.
- Only counts and the batch ID are logged, never reading values or keys.

### Batch history

Every accepted batch is recorded with its counts and conflicts (analyst and
above can read it):

- `GET /v1/organizations/{organizationId}/telemetry/batches?limit=&cursor=` —
  newest first, `{ items: [{ id, received, inserted, duplicates, conflicts,
  hasIdempotencyKey, receivedAt }], nextCursor }`.
- `GET /v1/organizations/{organizationId}/telemetry/batches/{batchId}` — counts,
  `submittedByUserId` and `conflicts[]` (`index`, `meterId`, `sequence`,
  `code`, `message`); `404` for a batch of another organization.

### Quality flags

Stored readings are checked for gaps and spikes (see
[ADR 0002](../../docs/adr/0002-telemetry-deduplication-and-quality-flags.md)).
Flags live in `reading_quality_flags` and never change a reading:

- **Gap:** intervals with no reading between two stored readings, as one flag
  from the first missing interval to the next reading (`missingIntervals`). A
  gap is unknown energy, not zero. The time after a meter's last reading is
  not a gap; the reading may still be on its way.
- **Spike:** a reading at least 4× the median of the meter's readings in the
  previous 24 hours and at least 1 kWh above it (`observedKwh`,
  `baselineKwh`). At least 8 readings are needed for a baseline.

Flags are recomputed inside the ingestion transaction for every batch that
stores new readings, from the reading before the new ones to 24 hours after
them. A late reading therefore shrinks or clears a gap and can change later
spike baselines; an identical resend changes nothing.

`GET /v1/organizations/{organizationId}/meters/{meterId}/quality-flags?kind=&from=&to=&limit=&cursor=`
(every member) lists one meter's flags in time order: `{ items: [{ id, kind,
intervalStart, intervalEnd, missingIntervals, sequence, observedKwh,
baselineKwh, ruleVersion, flaggedAt, updatedAt }], nextCursor }`. `from`/`to`
select flags overlapping the window and need an explicit offset
(`2026-03-29T00:00:00Z`); `kind` is `gap` or `spike`. A meter of another
organization is `404`.

### Building readings

`GET /v1/organizations/{organizationId}/buildings/{buildingId}/readings?from=&to=`
(every member) is the dashboard's initial load: every meter of the building
(by serial) with its readings in `[from, to)` and the quality flags that
overlap the window:

```json
{ "buildingId": "…", "from": "…", "to": "…",
  "meters": [{ "meterId": "…", "serial": "GW-HH-MAIN-01", "kind": "main", "intervalMinutes": 15,
               "readings": [{ "sequence": 1, "readingStart": "…", "energyKwh": 1.5 }],
               "qualityFlags": [{ "id": "…", "kind": "gap", "intervalStart": "…", "intervalEnd": "…", "missingIntervals": 4, … }] }] }
```

Readings have the same shape as in `ReadingsIngested` messages. Missing
intervals are left out, not returned as zero. `from` and `to` are required,
need an explicit offset and may be at most 48 hours apart (`422` otherwise).
A building of another organization is `404`.

## Realtime updates

Dashboards follow live readings over SignalR at `/hubs/telemetry` (see
[ADR 0003](../../docs/adr/0003-realtime-telemetry-updates.md)). The
connection uses the session cookie; without one, negotiation answers `401`.
It is closed when the session expires.

A new connection receives nothing until it subscribes:

| Hub method | Arguments | Result |
|---|---|---|
| `SubscribeBuilding` | `organizationId`, `buildingId` | `{ organizationId, buildingId }` |
| `UnsubscribeBuilding` | `organizationId`, `buildingId` | — |

Every member of the organization can subscribe to its buildings. A building
of another organization, or an organization the user is not a member of,
fails with the hub error `not_found` in both cases. A connection can follow at
most 20 buildings (`too_many_subscriptions`); repeating a subscription does
not count twice.

After a batch commits with new readings, each followed building gets one
`ReadingsIngested` message:

```json
{ "organizationId": "…", "buildingId": "…", "batchId": "…", "receivedAt": "…", "qualityFlagsChanged": true,
  "meters": [{ "meterId": "…", "readings": [{ "sequence": 1, "readingStart": "2026-04-01T00:00:00+00:00", "energyKwh": 1.5 }] }] }
```

Duplicates, conflicts, keyed replays and rejected batches send nothing. When
`qualityFlagsChanged` is true, reload the flags of the listed meters (the web
dashboard reloads the building readings). A push
that fails is logged with the batch and building IDs and does not fail the
batch; the readings are stored either way.

## Tariffs

Time-of-use tariffs price energy by building-local day and time (see
[ADR 0004](../../docs/adr/0004-time-of-use-tariffs.md)). Analysts and above
can read; only admins create tariffs and assign them.

| Method | Path | Notes |
|---|---|---|
| `GET` | `/v1/organizations/{id}/tariffs` | Name order, `limit`/`cursor` pages, `periodCount` |
| `POST` | `/v1/organizations/{id}/tariffs` | `201`; `409 tariff_name_taken` |
| `GET` | `/v1/organizations/{id}/tariffs/{tariffId}` | Tariff with its periods |
| `GET` | `/v1/organizations/{id}/buildings/{buildingId}/tariff-assignments` | Newest `effectiveFrom` first |
| `POST` | `/v1/organizations/{id}/buildings/{buildingId}/tariff-assignments` | `{ tariffId, effectiveFrom: "2026-07-01" }`; `409 tariff_assignment_exists` |

```json
{ "name": "Harbor Time-of-Use 2026", "currency": "EUR",
  "periods": [{ "name": "peak", "days": ["mon", "tue", "wed", "thu", "fri"], "start": "10:00", "end": "14:00", "ratePerKwh": 0.2236 }, …] }
```

- Periods cover every quarter hour of the week exactly once; otherwise `422`
  lists each gap and overlap under `periods`. A band past midnight is two
  periods (`22:00`–`24:00` and `00:00`–`06:00`).
- Times are `HH:mm` on a quarter hour; only `end` may be `24:00`. Prices are
  exact decimals from 0 to 1000 with at most six places. Currencies: AUD, BRL,
  CAD, CHF, COP, EUR, GBP, JPY, MXN, USD.
- Tariffs cannot be edited; to change prices, create a new tariff and assign
  it from a later date. The tariff in force on a local date is the assignment
  with the latest `effectiveFrom` on or before it.
- All of a building's assignments use one currency (`422` on `tariffId`
  otherwise). Tariffs and buildings of other organizations are reported as
  not found.

### Energy costs

`GET /v1/organizations/{id}/buildings/{buildingId}/costs?from=2026-06-01&to=2026-06-30`
(analyst+) prices the building's readings with its tariff assignments.

- `from`/`to` are building-local dates, both included, at most 92 days. The
  response gives the UTC `windowStart`/`windowEnd` they cover (a day starts at
  local midnight, or at the first local time after a skipped midnight).
- Each reading is priced by the period at its start on the building's wall
  clock, with the assignment in force on that local date. Readings before the
  first assignment count as `unpricedEnergyKwh`, never as free; without any
  assignment `currency` is `null`.
- `totals`, `periods` (one line per tariff, period name and price, in tariff
  order), `days` (every date in the range) and `meters` (every meter of the
  building, with `expectedReadings` for the window). Energy is exact; costs are
  rounded half away from zero to the currency's minor unit, and every total is
  rounded from its exact sum, so rounded lines may not add up to the total.

## Alerts

The analytics worker (`services/worker`) raises one alert for every current
anomaly, in the transaction that stores the anomaly; the API only reads them.
Rules are in [ADR 0007](../../docs/adr/0007-alerts-from-anomalies.md). Every
member can read alerts (operator+); other organizations' alerts are not found.

- `GET /v1/organizations/{id}/alerts` lists alerts newest first (by
  `raisedAt`, ties by ID) with kind, severity, building, meter serial, local
  date, UTC period, observed and expected kWh. Filters: `status`
  (`open`/`resolved`), `severity`, `kind`, `buildingId`, `meterId`; `limit`
  and `cursor` as elsewhere. Unknown values are `422` by field.
- `GET /v1/organizations/{id}/alerts/{alertId}` adds the period on the clock
  of the building's day (`localStartsAt`/`localEndsAt` with the offset in
  force, `timeZone`), reading count, upper kWh (sum of slot p90 values),
  `ratioToExpected` (`null` when nothing was expected), the evaluation's
  counts (expected, compared, unknown, excluded readings), the anomaly's
  `anomalySupersededAt`, `replacesAlertId`/`replacedByAlertId` and a
  plain-language `explanation` built from those numbers only.
- When a re-evaluated day supersedes an anomaly, its open or acknowledged
  alert becomes `resolved` with `resolution: "superseded"`, and the alert of
  an overlapping new anomaly points back at it with `replacesAlertId`.
- `POST /v1/organizations/{id}/alerts/{alertId}/acknowledge`
  `{ "version": 1, "note": "optional" }` moves an open alert to
  `acknowledged`.
- `POST /v1/organizations/{id}/alerts/{alertId}/resolve`
  `{ "version": 2, "resolution": "action_taken" | "expected_usage", "note": "…" }`
  resolves an open or acknowledged alert; the note is required (≤ 500
  characters). Both return the updated detail (`version`, `acknowledgedBy`,
  `resolvedBy`, `resolutionNote`, `allowedActions`, `history`). A version
  that is no longer current is `409 stale_version` (reload and retry); a
  move the status does not allow is `409 invalid_transition`; bad input is
  `422` by field. Rules: [ADR 0008](../../docs/adr/0008-alert-acknowledgment-workflow.md).

### Explanations

A model can write a short explanation of an alert, grounded in the alert's
own numbers ([ADR 0010](../../docs/adr/0010-alert-explanations-with-evidence-checks.md)).
Operators and above of the alert's organization:

- `POST /v1/organizations/{id}/alerts/{alertId}/explanations` builds the
  evidence (`E1` anomaly, `E2` day coverage, then each reading of the anomaly
  with its baseline slot median and p90), sends it with the prompt
  `alert-explanation.v1` to the configured model and checks the reply: exactly
  `summary` + 1–6 `points`, each citing 1–5 existing evidence IDs, every
  number taken from the cited evidence, no links or invisible characters.
  `201 { "created": true, "explanation": … }` with the summary, points,
  evidence, `evidenceDigest`, `model`, `promptVersion`, tokens, `requestedBy`
  and a fixed `caveat`. The same evidence, model and prompt return the stored
  draft (`200`, `created: false`). Errors: `502 model_output_invalid` (issue
  codes in `fields.output`, nothing stored), `503 model_unavailable`,
  `429 budget_exceeded`.
- `GET …/explanations` lists the alert's drafts newest first (at most 20);
  `GET …/explanations/{explanationId}` returns one.

Drafts are advice: nothing else changes. Logs carry IDs, model, token counts
and issue codes, never the text.

## Errors

Every error uses one envelope; `requestId` matches the `X-Request-ID` response
header (a well-formed incoming `X-Request-ID` is kept):

```json
{ "error": { "code": "validation_failed", "message": "One or more fields are invalid.", "requestId": "…", "fields": { "email": ["Email is required."] } } }
```

## Schema

Migration `AddIdentityAndOrganizations` creates `organizations` (unique
lowercase slug), `users` (unique normalized email, lockout columns) and
`memberships` (one role per user and organization, cascades on delete). Its
`Down` drops the three tables and is only safe before later tables reference
organizations.

Migration `AddBuildingsAndMeters` creates `buildings` (unique name per
organization, alternate key `(organization_id, id)`) and `meters` (unique
serial per organization, kind and interval checks, composite foreign key to
the building). Both use `RESTRICT` on delete so removing an organization or
building never silently removes meter history. `Down` drops both tables and is
only safe before telemetry references meters.

Migration `AddMeterReadingsHypertable` creates `meter_readings` and turns it
into a TimescaleDB hypertable on `reading_start` (7-day chunks):

| Column | Rule |
|---|---|
| `meter_id`, `reading_start` | primary key: one reading per meter and interval; `reading_start` is the UTC interval start, whole minutes |
| `organization_id` | composite foreign key `(organization_id, meter_id)` to `meters`, so a reading cannot belong to another tenant's meter (`RESTRICT` on delete) |
| `sequence` | interval counter from the meter, `>= 0`, indexed with `meter_id` to spot resent readings |
| `energy_kwh` | `numeric(12,3)`, `>= 0` |
| `received_at` | set by the database on insert |

Readings are immutable: a trigger rejects every `UPDATE`. A missing interval has
no row and is treated as unknown, never as zero. The migration needs the
`timescaledb` extension (created by the Compose init script). Its `Down` drops
the table with all stored readings, so dump `meter_readings` before rolling back
a database that holds real data.

Migration `AddTelemetryBatches` creates `telemetry_batches` (counts with a
check that inserted + duplicates + conflicts = received, optional idempotency
key with a partial unique index per organization, SHA-256 payload
fingerprint, submitting user set to null if the user is removed) and
`telemetry_batch_conflicts` (primary key `(batch_id, reading_index)`, code
check, cascades with its batch). `Down` drops both tables; readings are not
touched.

Migration `AddTariffs` creates `tariffs` (unique name per organization,
currency check), `tariff_periods` (key `(tariff_id, position)`,
`numeric(12,6)` prices, day-mask/quarter-hour/price checks, a trigger that
rejects updates) and `building_tariffs` (unique building + `effective_from`,
composite foreign keys to the building and the tariff of the same
organization).

Migration `AddAlerts` creates `alerts`: one per anomaly (unique
`anomaly_id`), composite foreign keys to the anomaly and to the replaced alert
of the same meter and organization (new alternate key on `meter_anomalies`),
status/resolution checks (open alerts have no resolution; resolved ones have a
resolution and `resolved_at >= raised_at`), and at most one replacement per
alert. It raises an open alert for every current anomaly already stored.

Migration `AddAlertAcknowledgment` adds `acknowledged_at`/`acknowledged_by_user_id`,
`resolved_by_user_id`, `resolution_note` and `version` (existing alerts start
at 1) to `alerts`, replaces the status/resolution/state checks, and creates
`alert_events` (one row per change, unique per alert and version, a trigger
refuses updates and deletes). `Down` refuses while any alert holds operator
work.
`Down` drops the table and the alternate key; anomalies are kept.

Migration `AddAlertExplanations` creates `alert_explanations` (draft
explanations with their evidence as jsonb, its SHA-256, model, model version,
prompt version and tokens; composite key to the alert of the same meter and
organization; unique per alert, evidence digest, model and prompt; a trigger
refuses updates and deletes). `Down` drops the table and the trigger function.
