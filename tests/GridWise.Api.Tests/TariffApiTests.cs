using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace GridWise.Api.Tests;

public sealed class TariffApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<HttpClient> SignedInClientAsync(string email)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/v1/auth/login", new { email, password = ApiFactory.Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private async Task<Dictionary<string, string>> OrganizationIdsAsync()
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        return (await admin.GetFromJsonAsync<JsonElement>("/v1/me")).GetProperty("memberships").EnumerateArray()
            .ToDictionary(m => m.GetProperty("organizationSlug").GetString()!, m => m.GetProperty("organizationId").GetString()!);
    }

    private static async Task<string> BuildingIdAsync(HttpClient client, string organizationId, string name)
    {
        var page = await client.GetFromJsonAsync<JsonElement>($"/v1/organizations/{organizationId}/buildings");
        return page.GetProperty("items").EnumerateArray()
            .Single(b => b.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");

    private static string UniqueName(string prefix) => $"{prefix} {Guid.NewGuid().ToString("N")[..12]}";

    private static object FlatTariff(string name, string currency = "EUR", decimal rate = 0.15m) => new
    {
        name,
        currency,
        periods = new[]
        {
            new { name = "flat", days = new[] { "mon", "tue", "wed", "thu", "fri", "sat", "sun" }, start = "00:00", end = "24:00", ratePerKwh = rate },
        },
    };

    [Fact]
    public async Task Analysts_read_the_seeded_tariff_with_its_periods_and_exact_rates()
    {
        var orgs = await OrganizationIdsAsync();
        var analyst = await SignedInClientAsync("analyst@gridwise.test");

        var page = await analyst.GetFromJsonAsync<JsonElement>($"/v1/organizations/{orgs["harbor-demo"]}/tariffs");
        var summary = page.GetProperty("items").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == "Harbor Time-of-Use 2026");
        Assert.Equal("EUR", summary.GetProperty("currency").GetString());
        Assert.Equal(7, summary.GetProperty("periodCount").GetInt32());
        Assert.DoesNotContain(page.GetProperty("items").EnumerateArray(),
            t => t.GetProperty("name").GetString() == "Lantern Night Saver 2026");

        var tariff = await analyst.GetFromJsonAsync<JsonElement>(
            $"/v1/organizations/{orgs["harbor-demo"]}/tariffs/{summary.GetProperty("id").GetString()}");
        var peak = tariff.GetProperty("periods")[2];
        Assert.Equal("peak", peak.GetProperty("name").GetString());
        Assert.Equal(new[] { "mon", "tue", "wed", "thu", "fri" }, peak.GetProperty("days").EnumerateArray().Select(d => d.GetString()));
        Assert.Equal("10:00", peak.GetProperty("start").GetString());
        Assert.Equal("14:00", peak.GetProperty("end").GetString());
        Assert.Equal(0.2236m, peak.GetProperty("ratePerKwh").GetDecimal());
        Assert.Equal("24:00", tariff.GetProperty("periods")[6].GetProperty("end").GetString());
    }

    [Fact]
    public async Task Operators_get_403_and_non_members_404()
    {
        var orgs = await OrganizationIdsAsync();
        var operatorClient = await SignedInClientAsync("operator@gridwise.test");
        var analyst = await SignedInClientAsync("analyst@gridwise.test");

        var forbidden = await operatorClient.GetAsync($"/v1/organizations/{orgs["harbor-demo"]}/tariffs");
        var hidden = await analyst.GetAsync($"/v1/organizations/{orgs["lantern-estates"]}/tariffs");

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Theory]
    [InlineData("analyst@gridwise.test")]
    [InlineData("manager@gridwise.test")]
    public async Task Only_admins_create_tariffs(string email)
    {
        var orgs = await OrganizationIdsAsync();
        var client = await SignedInClientAsync(email);

        var response = await client.PostAsJsonAsync($"/v1/organizations/{orgs["harbor-demo"]}/tariffs", FlatTariff(UniqueName("Denied")));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Admin_creates_a_tariff_and_reads_it_back()
    {
        var orgs = await OrganizationIdsAsync();
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var name = UniqueName("Night Saver");

        var created = await admin.PostAsJsonAsync($"/v1/organizations/{orgs["harbor-demo"]}/tariffs", new
        {
            name = $" {name} ",
            currency = "EUR",
            periods = new[]
            {
                new { name = "night", days = new[] { "mon", "tue", "wed", "thu", "fri", "sat", "sun" }, start = "00:00", end = "07:30", ratePerKwh = 0.091234m },
                new { name = "day", days = new[] { "mon", "tue", "wed", "thu", "fri", "sat", "sun" }, start = "07:30", end = "24:00", ratePerKwh = 0.2m },
            },
        });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(name, body.GetProperty("name").GetString());
        Assert.Equal(0.091234m, body.GetProperty("periods")[0].GetProperty("ratePerKwh").GetDecimal());

        var fetched = await admin.GetFromJsonAsync<JsonElement>(created.Headers.Location);
        Assert.Equal(2, fetched.GetProperty("periods").GetArrayLength());
        Assert.Equal("07:30", fetched.GetProperty("periods")[1].GetProperty("start").GetString());

        var duplicate = await admin.PostAsJsonAsync($"/v1/organizations/{orgs["harbor-demo"]}/tariffs", FlatTariff(name));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("tariff_name_taken", (await ErrorOf(duplicate)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Invalid_periods_return_field_errors_by_index()
    {
        var orgs = await OrganizationIdsAsync();
        var admin = await SignedInClientAsync("admin@gridwise.test");

        var response = await admin.PostAsJsonAsync($"/v1/organizations/{orgs["harbor-demo"]}/tariffs", new
        {
            name = UniqueName("Broken"),
            currency = "XYZ",
            periods = new object[]
            {
                new { name = "night", days = new[] { "mon", "funday" }, start = "22:00", end = "06:00", ratePerKwh = 0.1234567m },
                new { name = "", days = new[] { "tue" }, start = "07:10", end = "24:00", ratePerKwh = -1m },
            },
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var fields = (await ErrorOf(response)).GetProperty("fields");
        foreach (var key in new[]
                 {
                     "currency", "periods[0].days", "periods[0].end", "periods[0].ratePerKwh",
                     "periods[1].name", "periods[1].start", "periods[1].ratePerKwh",
                 })
        {
            Assert.True(fields.TryGetProperty(key, out _), $"missing {key}");
        }
        Assert.False(fields.TryGetProperty("periods", out _), "coverage is only checked once every period parses");
    }

    [Fact]
    public async Task Schedules_with_gaps_or_overlaps_are_refused()
    {
        var orgs = await OrganizationIdsAsync();
        var admin = await SignedInClientAsync("admin@gridwise.test");

        var response = await admin.PostAsJsonAsync($"/v1/organizations/{orgs["harbor-demo"]}/tariffs", new
        {
            name = UniqueName("Gappy"),
            currency = "EUR",
            periods = new[]
            {
                new { name = "weekday", days = new[] { "mon", "tue", "wed", "thu", "fri" }, start = "00:00", end = "24:00", ratePerKwh = 0.2m },
                new { name = "peak", days = new[] { "mon" }, start = "18:00", end = "20:00", ratePerKwh = 0.3m },
            },
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problems = (await ErrorOf(response)).GetProperty("fields").GetProperty("periods")
            .EnumerateArray().Select(p => p.GetString()).ToList();
        Assert.Contains("Periods 0 and 1 overlap on Monday at 18:00.", problems);
        Assert.Contains("Saturday 00:00–24:00 has no period.", problems);
        Assert.Contains("Sunday 00:00–24:00 has no period.", problems);
    }

    [Fact]
    public async Task Seeded_buildings_have_their_tariff_from_the_start_of_2026()
    {
        var orgs = await OrganizationIdsAsync();
        var analyst = await SignedInClientAsync("analyst@gridwise.test");
        var hall = await BuildingIdAsync(analyst, orgs["harbor-demo"], "Harbor Hall");

        var list = await analyst.GetFromJsonAsync<JsonElement>(
            $"/v1/organizations/{orgs["harbor-demo"]}/buildings/{hall}/tariff-assignments");

        var assignment = list.GetProperty("items").EnumerateArray()
            .Single(a => a.GetProperty("effectiveFrom").GetString() == "2026-01-01");
        Assert.Equal("Harbor Time-of-Use 2026", assignment.GetProperty("tariffName").GetString());
        Assert.Equal("EUR", assignment.GetProperty("currency").GetString());
    }

    [Fact]
    public async Task Admin_assigns_a_new_tariff_from_a_later_date_and_same_day_repeats_conflict()
    {
        var orgs = await OrganizationIdsAsync();
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var harbor = orgs["harbor-demo"];
        var buildingResponse = await admin.PostAsJsonAsync($"/v1/organizations/{harbor}/buildings",
            new { name = UniqueName("Tariff Annex"), timeZone = "Europe/Madrid" });
        var buildingId = (await buildingResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var first = await (await admin.PostAsJsonAsync($"/v1/organizations/{harbor}/tariffs", FlatTariff(UniqueName("Flat A"))))
            .Content.ReadFromJsonAsync<JsonElement>();
        var second = await (await admin.PostAsJsonAsync($"/v1/organizations/{harbor}/tariffs", FlatTariff(UniqueName("Flat B"), rate: 0.17m)))
            .Content.ReadFromJsonAsync<JsonElement>();
        var url = $"/v1/organizations/{harbor}/buildings/{buildingId}/tariff-assignments";

        var a = await admin.PostAsJsonAsync(url, new { tariffId = first.GetProperty("id").GetString(), effectiveFrom = "2026-01-01" });
        var b = await admin.PostAsJsonAsync(url, new { tariffId = second.GetProperty("id").GetString(), effectiveFrom = "2026-07-01" });
        var again = await admin.PostAsJsonAsync(url, new { tariffId = second.GetProperty("id").GetString(), effectiveFrom = "2026-07-01" });

        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        Assert.Equal(HttpStatusCode.Created, b.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("tariff_assignment_exists", (await ErrorOf(again)).GetProperty("code").GetString());

        var list = await admin.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(new[] { "2026-07-01", "2026-01-01" },
            list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("effectiveFrom").GetString()));
    }

    [Fact]
    public async Task Assignments_refuse_other_organizations_tariffs_mixed_currencies_and_bad_dates()
    {
        var orgs = await OrganizationIdsAsync();
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var harbor = orgs["harbor-demo"];
        var hall = await BuildingIdAsync(admin, harbor, "Harbor Hall");
        var lanternTariffs = await admin.GetFromJsonAsync<JsonElement>($"/v1/organizations/{orgs["lantern-estates"]}/tariffs");
        var lanternTariff = lanternTariffs.GetProperty("items")[0].GetProperty("id").GetString();
        var usd = await (await admin.PostAsJsonAsync($"/v1/organizations/{harbor}/tariffs", FlatTariff(UniqueName("Dollar"), "USD")))
            .Content.ReadFromJsonAsync<JsonElement>();
        var url = $"/v1/organizations/{harbor}/buildings/{hall}/tariff-assignments";

        var foreign = await admin.PostAsJsonAsync(url, new { tariffId = lanternTariff, effectiveFrom = "2026-02-01" });
        var mixed = await admin.PostAsJsonAsync(url, new { tariffId = usd.GetProperty("id").GetString(), effectiveFrom = "2026-02-01" });
        var badDate = await admin.PostAsJsonAsync(url, new { tariffId = usd.GetProperty("id").GetString(), effectiveFrom = "2026-02-30" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, foreign.StatusCode);
        Assert.Equal("Tariff not found.", (await ErrorOf(foreign)).GetProperty("fields").GetProperty("tariffId")[0].GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mixed.StatusCode);
        Assert.Contains("priced in EUR", (await ErrorOf(mixed)).GetProperty("fields").GetProperty("tariffId")[0].GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badDate.StatusCode);
        Assert.True((await ErrorOf(badDate)).GetProperty("fields").TryGetProperty("effectiveFrom", out _));
    }

    [Fact]
    public async Task Assignments_for_unknown_or_foreign_buildings_return_404()
    {
        var orgs = await OrganizationIdsAsync();
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var lanternHouse = await BuildingIdAsync(admin, orgs["lantern-estates"], "Lantern House");

        var response = await admin.GetAsync($"/v1/organizations/{orgs["harbor-demo"]}/buildings/{lanternHouse}/tariff-assignments");
        var create = await admin.PostAsJsonAsync($"/v1/organizations/{orgs["harbor-demo"]}/buildings/{Guid.NewGuid()}/tariff-assignments",
            new { tariffId = Guid.NewGuid(), effectiveFrom = "2026-01-01" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, create.StatusCode);
    }
}
