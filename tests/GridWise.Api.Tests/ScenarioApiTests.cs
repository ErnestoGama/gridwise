using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace GridWise.Api.Tests;

public sealed class ScenarioApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<HttpClient> SignedInClientAsync(string email)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/v1/auth/login", new { email, password = ApiFactory.Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private static async Task<Dictionary<string, string>> OrganizationsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/v1/me")).GetProperty("memberships").EnumerateArray()
            .ToDictionary(m => m.GetProperty("organizationSlug").GetString()!, m => m.GetProperty("organizationId").GetString()!);

    private static async Task<(Guid BuildingId, Guid MeterId)> MeterAsync(HttpClient client, string organizationId, string serial)
    {
        var page = await client.GetFromJsonAsync<JsonElement>($"/v1/organizations/{organizationId}/meters?limit=100");
        var meter = page.GetProperty("items").EnumerateArray().Single(m => m.GetProperty("serial").GetString() == serial);
        return (meter.GetProperty("buildingId").GetGuid(), meter.GetProperty("id").GetGuid());
    }

    private static async Task IngestAsync(HttpClient admin, string organizationId, Guid meterId, params (string Utc, decimal Kwh)[] readings)
    {
        var body = readings.Select(r =>
        {
            var start = DateTimeOffset.Parse(r.Utc, System.Globalization.CultureInfo.InvariantCulture);
            return new { meterId, sequence = start.ToUnixTimeSeconds() / 900, readingStart = start, energyKwh = r.Kwh };
        }).ToArray();
        var response = await admin.PostAsJsonAsync($"/v1/organizations/{organizationId}/telemetry/batches", new { readings = body });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<JsonElement> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");

    private static object[] EveningShiftAndWeekendCut() =>
    [
        // Half of Monday's late-morning peak load moves 12 hours later, into the valley.
        new { kind = "shift_load", days = new[] { "mon" }, start = "10:00", end = "12:00", percent = 50, shiftMinutes = 720 },
        new { kind = "reduce_load", days = new[] { "sat" }, start = "00:00", end = "24:00", percent = 30 },
    ];

    [Fact]
    public async Task Analysts_save_a_scenario_and_compare_its_cost_with_the_measured_week()
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var org = (await OrganizationsAsync(admin))["harbor-demo"];
        var (building, main) = await MeterAsync(admin, org, "GW-HH-MAIN-01");
        await IngestAsync(admin, org, main,
            ("2026-07-06T08:00:00Z", 4.000m),  // Monday 10:00 CEST peak
            ("2026-07-06T09:00:00Z", 2.000m),  // Monday 11:00 CEST peak
            ("2026-07-11T10:00:00Z", 10.000m)); // Saturday 12:00 CEST valley

        var analyst = await SignedInClientAsync("analyst@gridwise.test");
        var response = await analyst.PostAsJsonAsync($"/v1/organizations/{org}/scenarios", new
        {
            buildingId = building,
            name = "  Late HVAC start  ",
            from = "2026-07-06",
            to = "2026-07-12",
            changes = EveningShiftAndWeekendCut(),
            note = "First draft",
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(created.GetProperty("created").GetBoolean());
        Assert.Equal("Late HVAC start", created.GetProperty("name").GetString());
        Assert.Equal("Harbor Hall", created.GetProperty("buildingName").GetString());
        Assert.Equal(1, created.GetProperty("latestVersion").GetInt32());
        Assert.Equal("Arjun Analyst", created.GetProperty("createdBy").GetProperty("displayName").GetString());
        var current = created.GetProperty("current");
        Assert.Equal("First draft", current.GetProperty("note").GetString());
        Assert.Matches("^[0-9a-f]{64}$", current.GetProperty("contentDigest").GetString()!);
        var firstChange = current.GetProperty("changes")[0];
        Assert.Equal(["mon"], firstChange.GetProperty("days").EnumerateArray().Select(d => d.GetString()));
        Assert.Equal(("10:00", "12:00", 720), (firstChange.GetProperty("start").GetString(), firstChange.GetProperty("end").GetString(),
            firstChange.GetProperty("shiftMinutes").GetInt32()));
        Assert.Equal(JsonValueKind.Null, current.GetProperty("changes")[1].GetProperty("shiftMinutes").ValueKind);

        var id = created.GetProperty("id").GetString();
        var comparison = await analyst.GetFromJsonAsync<JsonElement>($"/v1/organizations/{org}/scenarios/{id}/comparison");

        Assert.Equal(1, comparison.GetProperty("version").GetInt32());
        Assert.Equal(current.GetProperty("contentDigest").GetString(), comparison.GetProperty("contentDigest").GetString());
        Assert.Equal("EUR", comparison.GetProperty("currency").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-07-05T22:00:00Z"), comparison.GetProperty("windowStart").GetDateTimeOffset());
        Assert.Equal(3, comparison.GetProperty("measuredReadings").GetInt32());
        // Baseline: 6 kWh × 0.2236 + 10 kWh × 0.0821 = 2.1626 → 2.16.
        var baseline = comparison.GetProperty("baseline");
        Assert.Equal((16m, 2.16m), (baseline.GetProperty("energyKwh").GetDecimal(), baseline.GetProperty("cost").GetDecimal()));
        // Scenario: 3 × 0.2236 + 3 × 0.0821 + 7 × 0.0821 = 1.4918 → 1.49.
        var scenario = comparison.GetProperty("scenario");
        Assert.Equal((13m, 1.49m), (scenario.GetProperty("energyKwh").GetDecimal(), scenario.GetProperty("cost").GetDecimal()));
        var difference = comparison.GetProperty("difference");
        Assert.Equal((-3m, -0.67m), (difference.GetProperty("energyKwh").GetDecimal(), difference.GetProperty("cost").GetDecimal()));

        var periods = comparison.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(["valley", "peak"], periods.Select(p => p.GetProperty("period").GetString()));
        Assert.Equal([(10m, 10m), (6m, 3m)],
            periods.Select(p => (p.GetProperty("baselineEnergyKwh").GetDecimal(), p.GetProperty("scenarioEnergyKwh").GetDecimal())));

        var effects = comparison.GetProperty("changes").EnumerateArray().ToList();
        Assert.Equal([(2, 6m, 3m, 0m), (1, 10m, 0m, 3m)], effects.Select(e => (
            e.GetProperty("readings").GetInt32(), e.GetProperty("matchedKwh").GetDecimal(),
            e.GetProperty("movedKwh").GetDecimal(), e.GetProperty("removedKwh").GetDecimal())));
        Assert.NotEmpty(comparison.GetProperty("assumptions").EnumerateArray());
    }

    [Fact]
    public async Task Each_save_is_a_new_version_unless_nothing_changed_and_stale_saves_are_refused()
    {
        var analyst = await SignedInClientAsync("analyst@gridwise.test");
        var org = (await OrganizationsAsync(analyst))["harbor-demo"];
        var (building, _) = await MeterAsync(analyst, org, "GW-HH-HVAC-01");
        var created = await (await analyst.PostAsJsonAsync($"/v1/organizations/{org}/scenarios", new
        {
            buildingId = building,
            name = "Versioned",
            from = "2026-08-03",
            to = "2026-08-09",
            changes = new[] { new { kind = "reduce_load", days = new[] { "sun" }, start = "08:00", end = "20:00", percent = 20 } },
        })).Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString();
        var firstDigest = created.GetProperty("current").GetProperty("contentDigest").GetString();
        var url = $"/v1/organizations/{org}/scenarios/{id}/versions";

        var second = await analyst.PostAsJsonAsync(url, new
        {
            baseVersion = 1,
            from = "2026-08-03",
            to = "2026-08-09",
            note = "Deeper cut",
            changes = new[] { new { kind = "reduce_load", days = new[] { "sun" }, start = "08:00", end = "20:00", percent = 40 } },
        });
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var body = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("latestVersion").GetInt32());
        Assert.Equal(40, body.GetProperty("current").GetProperty("changes")[0].GetProperty("percent").GetInt32());
        Assert.Equal([2, 1], body.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("version").GetInt32()));

        // The same content again (another note) stores nothing.
        var repeat = await analyst.PostAsJsonAsync(url, new
        {
            baseVersion = 2,
            from = "2026-08-03",
            to = "2026-08-09",
            note = "Same again",
            changes = new[] { new { kind = "reduce_load", days = new[] { "sun" }, start = "08:00", end = "20:00", percent = 40 } },
        });
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        var repeated = await repeat.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(repeated.GetProperty("created").GetBoolean());
        Assert.Equal(2, repeated.GetProperty("latestVersion").GetInt32());
        Assert.Equal("Deeper cut", repeated.GetProperty("current").GetProperty("note").GetString());

        // A tab that still shows version 1 cannot overwrite version 2.
        var stale = await analyst.PostAsJsonAsync(url, new
        {
            baseVersion = 1,
            from = "2026-08-03",
            to = "2026-08-10",
            changes = new[] { new { kind = "reduce_load", days = new[] { "sun" }, start = "08:00", end = "20:00", percent = 10 } },
        });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("stale_version", (await ErrorOf(stale)).GetProperty("code").GetString());

        // Older versions stay readable and comparable exactly as saved.
        var v1 = await analyst.GetFromJsonAsync<JsonElement>($"{url}/1");
        Assert.Equal(20, v1.GetProperty("changes")[0].GetProperty("percent").GetInt32());
        var oldComparison = await analyst.GetFromJsonAsync<JsonElement>($"/v1/organizations/{org}/scenarios/{id}/comparison?version=1");
        Assert.Equal(firstDigest, oldComparison.GetProperty("contentDigest").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await analyst.GetAsync($"{url}/3")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await analyst.GetAsync($"/v1/organizations/{org}/scenarios/{id}/comparison?version=3")).StatusCode);
    }

    [Fact]
    public async Task Invalid_scenarios_are_refused_field_by_field()
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var orgs = await OrganizationsAsync(admin);
        var org = orgs["harbor-demo"];
        var (building, _) = await MeterAsync(admin, org, "GW-QW-MAIN-01");
        var (foreignBuilding, _) = await MeterAsync(admin, orgs["lantern-estates"], "GW-LH-MAIN-01");
        var analyst = await SignedInClientAsync("analyst@gridwise.test");
        var url = $"/v1/organizations/{org}/scenarios";

        var empty = await analyst.PostAsJsonAsync(url, new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, empty.StatusCode);
        var fields = (await ErrorOf(empty)).GetProperty("fields");
        Assert.All(new[] { "buildingId", "name", "from", "to", "changes" }, f => Assert.True(fields.TryGetProperty(f, out _), f));

        var bad = await analyst.PostAsJsonAsync(url, new
        {
            buildingId = foreignBuilding,
            name = "Bad",
            from = "2026-01-01",
            to = "2026-06-30",
            changes = new object[]
            {
                new { kind = "shift_load", days = new[] { "mon" }, start = "20:00", end = "23:00", percent = 50, shiftMinutes = 120 },
                new { kind = "reduce_load", days = new[] { "mon", "mon" }, start = "10:07", end = "09:00", percent = 0, shiftMinutes = 15 },
                new { kind = "pause", days = new[] { "tue" }, start = "10:00", end = "11:00", percent = 10 },
            },
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        fields = (await ErrorOf(bad)).GetProperty("fields");
        var keys = fields.EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.Equal(
            new HashSet<string>
            {
                "buildingId", "to", "changes[0].shiftMinutes", "changes[1].days", "changes[1].start",
                "changes[1].percent", "changes[1].shiftMinutes", "changes[2].kind",
            },
            keys);
        Assert.Equal("Building not found.", fields.GetProperty("buildingId")[0].GetString());

        var overlap = await analyst.PostAsJsonAsync(url, new
        {
            buildingId = building,
            name = "Overlap",
            from = "2026-01-05",
            to = "2026-01-11",
            changes = new object[]
            {
                new { kind = "reduce_load", days = new[] { "mon", "tue" }, start = "08:00", end = "12:00", percent = 10 },
                new { kind = "shift_load", days = new[] { "tue" }, start = "11:45", end = "13:00", percent = 10, shiftMinutes = 60 },
            },
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, overlap.StatusCode);
        Assert.Contains("overlaps change 1", (await ErrorOf(overlap)).GetProperty("fields").GetProperty("changes[1]")[0].GetString());

        var ok = new
        {
            buildingId = building,
            name = "Taken",
            from = "2026-01-05",
            to = "2026-01-11",
            changes = new[] { new { kind = "reduce_load", days = new[] { "mon" }, start = "08:00", end = "12:00", percent = 10 } },
        };
        Assert.Equal(HttpStatusCode.Created, (await analyst.PostAsJsonAsync(url, ok)).StatusCode);
        var taken = await analyst.PostAsJsonAsync(url, ok with { name = " Taken" });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal("scenario_name_taken", (await ErrorOf(taken)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Operators_and_outsiders_cannot_read_or_save_scenarios()
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var orgs = await OrganizationsAsync(admin);
        var (lanternBuilding, _) = await MeterAsync(admin, orgs["lantern-estates"], "GW-LH-MAIN-01");
        var lantern = await (await admin.PostAsJsonAsync($"/v1/organizations/{orgs["lantern-estates"]}/scenarios", new
        {
            buildingId = lanternBuilding,
            name = "Night move",
            from = "2026-02-02",
            to = "2026-02-08",
            changes = new[] { new { kind = "shift_load", days = new[] { "mon" }, start = "18:00", end = "19:00", percent = 50, shiftMinutes = 300 } },
        })).Content.ReadFromJsonAsync<JsonElement>();
        var lanternId = lantern.GetProperty("id").GetString();

        var operatorClient = await SignedInClientAsync("operator@gridwise.test");
        var harbor = orgs["harbor-demo"];
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.GetAsync($"/v1/organizations/{harbor}/scenarios")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await operatorClient.PostAsJsonAsync($"/v1/organizations/{harbor}/scenarios", new { name = "x" })).StatusCode);

        var analyst = await SignedInClientAsync("analyst@gridwise.test");
        Assert.Equal(HttpStatusCode.NotFound,
            (await analyst.GetAsync($"/v1/organizations/{orgs["lantern-estates"]}/scenarios/{lanternId}")).StatusCode);
        // Another organization's scenario under the caller's own organization is just missing.
        Assert.Equal(HttpStatusCode.NotFound, (await analyst.GetAsync($"/v1/organizations/{harbor}/scenarios/{lanternId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await analyst.GetAsync($"/v1/organizations/{harbor}/scenarios/{lanternId}/comparison")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await analyst.PostAsJsonAsync($"/v1/organizations/{harbor}/scenarios/{lanternId}/versions", new { baseVersion = 1 })).StatusCode);

        var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/v1/organizations/{harbor}/scenarios")).StatusCode);
    }

    [Fact]
    public async Task Scenarios_are_listed_newest_first_per_building_with_cursor_paging()
    {
        var analyst = await SignedInClientAsync("analyst@gridwise.test");
        var org = (await OrganizationsAsync(analyst))["harbor-demo"];
        var (building, _) = await MeterAsync(analyst, org, "GW-QW-HVAC-01");
        var (other, _) = await MeterAsync(analyst, org, "GW-HH-MAIN-01");
        foreach (var (target, name) in new[] { (building, "List A"), (building, "List B"), (other, "List C"), (building, "List D") })
        {
            var response = await analyst.PostAsJsonAsync($"/v1/organizations/{org}/scenarios", new
            {
                buildingId = target,
                name,
                from = "2026-03-02",
                to = "2026-03-08",
                changes = new[] { new { kind = "reduce_load", days = new[] { "fri" }, start = "17:00", end = "19:00", percent = 15 } },
            });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var url = $"/v1/organizations/{org}/scenarios?buildingId={building}&limit=2";
        var first = await analyst.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(["List D", "List B"], first.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        var cursor = first.GetProperty("nextCursor").GetString();
        var second = await analyst.GetFromJsonAsync<JsonElement>($"{url}&cursor={cursor}");
        var names = second.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToList();
        Assert.Contains("List A", names);
        Assert.DoesNotContain("List C", names);

        var badCursor = await analyst.GetAsync($"/v1/organizations/{org}/scenarios?cursor=bm9wZQ");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badCursor.StatusCode);
    }
}
