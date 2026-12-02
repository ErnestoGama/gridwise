using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace GridWise.Api.Tests;

public sealed class CostApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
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

    /// <summary>Ingests readings with a sequence derived from the start, so repeats across tests are duplicates, not conflicts.</summary>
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

    private static string Url(string organizationId, Guid buildingId, string? from, string? to) =>
        $"/v1/organizations/{organizationId}/buildings/{buildingId}/costs?from={from}&to={to}";

    private static async Task<JsonElement> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");

    [Fact]
    public async Task Analysts_get_costs_by_period_day_and_meter_in_local_time()
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var org = (await OrganizationsAsync(admin))["harbor-demo"];
        var (building, main) = await MeterAsync(admin, org, "GW-HH-MAIN-01");
        await IngestAsync(admin, org, main,
            ("2026-06-14T21:45:00Z", 1.500m), // Sunday 23:45 local: before the report
            ("2026-06-15T06:00:00Z", 2.000m), // Monday 08:00 CEST shoulder
            ("2026-06-15T08:00:00Z", 3.000m), // Monday 10:00 CEST peak
            ("2026-06-15T22:00:00Z", 1.000m)); // Tuesday 00:00 CEST valley

        var analyst = await SignedInClientAsync("analyst@gridwise.test");
        var body = await analyst.GetFromJsonAsync<JsonElement>(Url(org, building, "2026-06-15", "2026-06-16"));

        Assert.Equal("EUR", body.GetProperty("currency").GetString());
        Assert.Equal("Europe/Madrid", body.GetProperty("timeZone").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-06-14T22:00:00Z"), body.GetProperty("windowStart").GetDateTimeOffset());
        Assert.Equal(DateTimeOffset.Parse("2026-06-16T22:00:00Z"), body.GetProperty("windowEnd").GetDateTimeOffset());

        var totals = body.GetProperty("totals");
        Assert.Equal(6.000m, totals.GetProperty("energyKwh").GetDecimal());
        Assert.Equal(6.000m, totals.GetProperty("pricedEnergyKwh").GetDecimal());
        Assert.Equal(3, totals.GetProperty("readings").GetInt32());
        // Exact 0.2628 + 0.6708 + 0.0821 = 1.0157 → 1.02, while the rounded lines add up to 1.01.
        Assert.Equal(1.02m, totals.GetProperty("cost").GetDecimal());

        var periods = body.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(["valley", "shoulder", "peak"], periods.Select(p => p.GetProperty("period").GetString()));
        Assert.Equal([0.08m, 0.26m, 0.67m], periods.Select(p => p.GetProperty("cost").GetDecimal()));
        Assert.All(periods, p => Assert.Equal("Harbor Time-of-Use 2026", p.GetProperty("tariffName").GetString()));

        var days = body.GetProperty("days").EnumerateArray().ToList();
        Assert.Equal(["2026-06-15", "2026-06-16"], days.Select(d => d.GetProperty("date").GetString()));
        Assert.Equal([5.000m, 1.000m], days.Select(d => d.GetProperty("energyKwh").GetDecimal()));
        Assert.Equal([0.93m, 0.08m], days.Select(d => d.GetProperty("cost").GetDecimal()));

        var meters = body.GetProperty("meters").EnumerateArray().ToList();
        Assert.Equal(["GW-HH-HVAC-01", "GW-HH-MAIN-01"], meters.Select(m => m.GetProperty("serial").GetString()));
        Assert.Equal(0, meters[0].GetProperty("readings").GetInt32());
        Assert.Equal(3, meters[1].GetProperty("readings").GetInt32());
        Assert.Equal(192, meters[1].GetProperty("expectedReadings").GetInt32());
    }

    [Fact]
    public async Task Energy_before_the_first_tariff_is_reported_as_unpriced()
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var org = (await OrganizationsAsync(admin))["harbor-demo"];
        var (building, main) = await MeterAsync(admin, org, "GW-HH-MAIN-01");
        await IngestAsync(admin, org, main, ("2025-12-31T12:00:00Z", 4.000m), ("2026-01-01T06:00:00Z", 1.000m));

        var body = await admin.GetFromJsonAsync<JsonElement>(Url(org, building, "2025-12-31", "2026-01-01"));

        var totals = body.GetProperty("totals");
        Assert.Equal(5.000m, totals.GetProperty("energyKwh").GetDecimal());
        Assert.Equal(1.000m, totals.GetProperty("pricedEnergyKwh").GetDecimal());
        Assert.Equal(4.000m, totals.GetProperty("unpricedEnergyKwh").GetDecimal());
        Assert.Equal(1, totals.GetProperty("unpricedReadings").GetInt32());
        Assert.Equal(0.08m, totals.GetProperty("cost").GetDecimal());
    }

    [Fact]
    public async Task A_later_assignment_prices_its_days_with_the_new_tariff()
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var org = (await OrganizationsAsync(admin))["harbor-demo"];
        var (building, main) = await MeterAsync(admin, org, "GW-HH-MAIN-01");
        var tariff = await admin.PostAsJsonAsync($"/v1/organizations/{org}/tariffs", new
        {
            name = "Harbor Flat 2026-H2",
            currency = "EUR",
            periods = new[] { new { name = "flat", days = new[] { "mon", "tue", "wed", "thu", "fri", "sat", "sun" }, start = "00:00", end = "24:00", ratePerKwh = 0.1m } },
        });
        Assert.Equal(HttpStatusCode.Created, tariff.StatusCode);
        var tariffId = (await tariff.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var assigned = await admin.PostAsJsonAsync(
            $"/v1/organizations/{org}/buildings/{building}/tariff-assignments", new { tariffId, effectiveFrom = "2026-11-02" });
        Assert.Equal(HttpStatusCode.Created, assigned.StatusCode);
        await IngestAsync(admin, org, main, ("2026-11-01T22:45:00Z", 1.000m), ("2026-11-01T23:00:00Z", 2.000m));

        var body = await admin.GetFromJsonAsync<JsonElement>(Url(org, building, "2026-11-01", "2026-11-02"));

        var periods = body.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(["Harbor Time-of-Use 2026", "Harbor Flat 2026-H2"], periods.Select(p => p.GetProperty("tariffName").GetString()));
        Assert.Equal(tariffId, periods[1].GetProperty("tariffId").GetGuid());
        Assert.Equal(0.2m, periods[1].GetProperty("cost").GetDecimal());
        Assert.Equal(0.28m, body.GetProperty("totals").GetProperty("cost").GetDecimal());
    }

    [Fact]
    public async Task Operators_get_403_non_members_404_and_other_organizations_buildings_404()
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var orgs = await OrganizationsAsync(admin);
        var (harborBuilding, _) = await MeterAsync(admin, orgs["harbor-demo"], "GW-HH-MAIN-01");
        var (lanternBuilding, _) = await MeterAsync(admin, orgs["lantern-estates"], "GW-LH-MAIN-01");
        var operatorClient = await SignedInClientAsync("operator@gridwise.test");
        var analyst = await SignedInClientAsync("analyst@gridwise.test");

        var forbidden = await operatorClient.GetAsync(Url(orgs["harbor-demo"], harborBuilding, "2026-06-01", "2026-06-30"));
        var nonMember = await analyst.GetAsync(Url(orgs["lantern-estates"], lanternBuilding, "2026-06-01", "2026-06-30"));
        var otherOrganization = await admin.GetAsync(Url(orgs["harbor-demo"], lanternBuilding, "2026-06-01", "2026-06-30"));

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, nonMember.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherOrganization.StatusCode);
        Assert.Equal("Building not found.", (await ErrorOf(otherOrganization)).GetProperty("message").GetString());
    }

    [Theory]
    [InlineData(null, "2026-06-30", "from")]
    [InlineData("2026-06-01", null, "to")]
    [InlineData("2026-6-1", "2026-06-30", "from")]
    [InlineData("2026-06-01T00:00:00Z", "2026-06-30", "from")]
    [InlineData("2026-06-01", "1999-12-31", "to")]
    [InlineData("2026-06-30", "2026-06-01", "to")]
    [InlineData("2026-01-01", "2026-04-03", "to")]
    public async Task Invalid_date_ranges_are_422_on_the_field(string? from, string? to, string field)
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var org = (await OrganizationsAsync(admin))["harbor-demo"];
        var (building, _) = await MeterAsync(admin, org, "GW-HH-MAIN-01");

        var response = await admin.GetAsync(Url(org, building, from, to));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.True((await ErrorOf(response)).GetProperty("fields").TryGetProperty(field, out _));
    }

    [Fact]
    public async Task A_full_quarter_is_allowed()
    {
        var admin = await SignedInClientAsync("admin@gridwise.test");
        var org = (await OrganizationsAsync(admin))["harbor-demo"];
        var (building, _) = await MeterAsync(admin, org, "GW-HH-MAIN-01");

        var body = await admin.GetFromJsonAsync<JsonElement>(Url(org, building, "2026-01-01", "2026-04-02"));

        Assert.Equal(92, body.GetProperty("days").GetArrayLength());
    }
}
