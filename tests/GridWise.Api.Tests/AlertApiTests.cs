using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GridWise.Api.Alerts;
using GridWise.Api.Analytics;
using GridWise.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GridWise.Api.Tests;

/// <summary>
/// Read side of the alerts the worker raises (AC-05.26 to AC-05.29). Each test
/// gets its own API and database, and writes alerts the way the worker does:
/// baseline → evaluation → anomaly → alert.
/// </summary>
public sealed class AlertApiTests
{
    private static readonly DateOnly Day = new(2026, 7, 1);
    // 1 July starts at 22:00 UTC on 30 June in Madrid (CEST, +02:00).
    private static readonly DateTimeOffset MadridDayStart = new(2026, 6, 30, 22, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Raised = new(2026, 7, 2, 6, 0, 0, TimeSpan.Zero);

    private sealed record Seeded(ApiFactory Factory, string Harbor, string Lantern);

    private static async Task<Seeded> StartAsync()
    {
        var factory = new ApiFactory();
        await factory.InitializeAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GridWiseDbContext>();
        var orgs = await db.Organizations.ToDictionaryAsync(o => o.Slug, o => o.Id.ToString());
        return new Seeded(factory, orgs["harbor-demo"], orgs["lantern-estates"]);
    }

    private static async Task<HttpClient> SignInAsync(ApiFactory factory, string email)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/v1/auth/login", new { email, password = ApiFactory.Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private sealed record AlertSpec(
        string Serial, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Kind = "overnight_load",
        string Severity = "high", decimal Observed = 32m, decimal Expected = 8m, decimal Upper = 10m,
        DateTimeOffset? RaisedAt = null, bool Resolved = false, Guid? Replaces = null, DateOnly? LocalDate = null);

    private static async Task<Guid> AddAlertAsync(ApiFactory factory, AlertSpec spec)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GridWiseDbContext>();
        var meter = await db.Meters.Include(m => m.Building).SingleAsync(m => m.Serial == spec.Serial);
        var baseline = new MeterBaseline
        {
            OrganizationId = meter.OrganizationId,
            MeterId = meter.Id,
            TimeZone = meter.Building.TimeZone,
            IntervalMinutes = 60,
            WindowStart = MadridDayStart.AddDays(-28),
            WindowEnd = MadridDayStart,
            RuleVersion = 1,
            ExpectedReadings = 672,
            UsedReadings = 672,
            SourceDigest = new string('a', 64),
        };
        var evaluation = new AnomalyEvaluation
        {
            OrganizationId = meter.OrganizationId,
            MeterId = meter.Id,
            LocalDate = spec.LocalDate ?? Day,
            RuleVersion = 1,
            BaselineId = baseline.Id,
            TimeZone = meter.Building.TimeZone,
            DayStart = MadridDayStart,
            DayEnd = MadridDayStart.AddDays(1),
            ExpectedReadings = 24,
            ComparedReadings = 22,
            UnknownReadings = 1,
            ExcludedReadings = 1,
            AnomalyCount = 1,
            SourceDigest = new string('b', 64),
            EvaluatedAt = Raised,
        };
        var anomaly = new MeterAnomaly
        {
            OrganizationId = meter.OrganizationId,
            MeterId = meter.Id,
            EvaluationId = evaluation.Id,
            Kind = spec.Kind,
            Severity = spec.Severity,
            RuleVersion = 1,
            LocalDate = spec.LocalDate ?? Day,
            StartsAt = spec.StartsAt,
            EndsAt = spec.EndsAt,
            ReadingCount = (int)(spec.EndsAt - spec.StartsAt).TotalHours,
            ObservedKwh = spec.Observed,
            ExpectedKwh = spec.Expected,
            UpperKwh = spec.Upper,
            DetectedAt = Raised,
            SupersededAt = spec.Resolved ? Raised.AddHours(1) : null,
        };
        var raisedAt = spec.RaisedAt ?? Raised;
        var alert = new Alert
        {
            OrganizationId = meter.OrganizationId,
            MeterId = meter.Id,
            AnomalyId = anomaly.Id,
            Status = spec.Resolved ? AlertRules.Resolved : AlertRules.Open,
            Resolution = spec.Resolved ? AlertRules.Superseded : null,
            RaisedAt = raisedAt,
            ResolvedAt = spec.Resolved ? raisedAt.AddHours(1) : null,
            ReplacesAlertId = spec.Replaces,
        };
        db.AddRange(baseline, evaluation, anomaly, alert);
        await db.SaveChangesAsync();
        return alert.Id;
    }

    private static async Task<List<JsonElement>> ItemsAsync(HttpClient client, string url) =>
        (await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("items").EnumerateArray().ToList();

    [Fact]
    public async Task Alerts_are_listed_newest_first_with_their_building_and_meter_and_can_be_filtered()
    {
        var (factory, harbor, _) = await StartAsync();
        await using var host = factory;
        var night = await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(5)));
        var day = await AddAlertAsync(factory, new("GW-QW-HVAC-01", MadridDayStart.AddHours(14), MadridDayStart.AddHours(16),
            Kind: "high_consumption", Severity: "medium", RaisedAt: Raised.AddHours(1)));
        var old = await AddAlertAsync(factory, new("GW-HH-HVAC-01", MadridDayStart.AddHours(2), MadridDayStart.AddHours(4),
            Severity: "low", RaisedAt: Raised.AddHours(-1), Resolved: true));
        var operatorClient = await SignInAsync(factory, "operator@gridwise.test");
        var url = $"/v1/organizations/{harbor}/alerts";

        var all = await ItemsAsync(operatorClient, url);
        Assert.Equal([day, night, old], all.Select(a => a.GetProperty("id").GetGuid()));
        var first = all[1];
        Assert.Equal("open", first.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("resolution").ValueKind);
        Assert.Equal("overnight_load", first.GetProperty("kind").GetString());
        Assert.Equal("Harbor Hall", first.GetProperty("buildingName").GetString());
        Assert.Equal("GW-HH-MAIN-01", first.GetProperty("meterSerial").GetString());
        Assert.Equal("2026-07-01", first.GetProperty("localDate").GetString());
        Assert.Equal(32m, first.GetProperty("observedKwh").GetDecimal());
        Assert.Equal("superseded", all[2].GetProperty("resolution").GetString());

        Assert.Equal([day, night], (await ItemsAsync(operatorClient, $"{url}?status=open")).Select(a => a.GetProperty("id").GetGuid()));
        Assert.Equal([old], (await ItemsAsync(operatorClient, $"{url}?status=resolved")).Select(a => a.GetProperty("id").GetGuid()));
        Assert.Equal([day], (await ItemsAsync(operatorClient, $"{url}?severity=medium")).Select(a => a.GetProperty("id").GetGuid()));
        Assert.Equal([night, old], (await ItemsAsync(operatorClient, $"{url}?kind=overnight_load")).Select(a => a.GetProperty("id").GetGuid()));
        var harborHall = first.GetProperty("buildingId").GetGuid();
        Assert.Equal([night, old], (await ItemsAsync(operatorClient, $"{url}?buildingId={harborHall}")).Select(a => a.GetProperty("id").GetGuid()));
        var meter = first.GetProperty("meterId").GetGuid();
        Assert.Equal([night], (await ItemsAsync(operatorClient, $"{url}?meterId={meter}")).Select(a => a.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task Pages_follow_the_raised_time_and_break_ties_by_id()
    {
        var (factory, harbor, _) = await StartAsync();
        await using var host = factory;
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(i * 2), MadridDayStart.AddHours(i * 2 + 1),
                RaisedAt: i < 3 ? Raised : Raised.AddHours(1))));
        }
        var client = await SignInAsync(factory, "operator@gridwise.test");

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await client.GetFromJsonAsync<JsonElement>(
                $"/v1/organizations/{harbor}/alerts?limit=2" + (cursor is null ? "" : $"&cursor={cursor}"));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(a => a.GetProperty("id").GetGuid()));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        var expected = ids.Skip(3).OrderByDescending(id => id).Concat(ids.Take(3).OrderByDescending(id => id));
        Assert.Equal(expected, seen);
    }

    [Fact]
    public async Task Detail_explains_the_anomaly_on_the_building_clock_and_links_replacements()
    {
        var (factory, harbor, _) = await StartAsync();
        await using var host = factory;
        var old = await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(5),
            RaisedAt: Raised.AddHours(-2), Resolved: true));
        var current = await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(3),
            Observed: 16m, Expected: 4m, Upper: 5m, Replaces: old));
        var client = await SignInAsync(factory, "operator@gridwise.test");

        var detail = await client.GetFromJsonAsync<JsonElement>($"/v1/organizations/{harbor}/alerts/{current}");

        Assert.Equal("Europe/Madrid", detail.GetProperty("timeZone").GetString());
        Assert.Equal(new DateTimeOffset(2026, 6, 30, 23, 0, 0, TimeSpan.Zero), detail.GetProperty("startsAt").GetDateTimeOffset());
        Assert.Equal("2026-07-01T01:00:00+02:00", detail.GetProperty("localStartsAt").GetString());
        Assert.Equal("2026-07-01T03:00:00+02:00", detail.GetProperty("localEndsAt").GetString());
        Assert.Equal(2, detail.GetProperty("readingCount").GetInt32());
        Assert.Equal(4m, detail.GetProperty("ratioToExpected").GetDecimal());
        Assert.Equal(5m, detail.GetProperty("upperKwh").GetDecimal());
        var evaluation = detail.GetProperty("evaluation");
        Assert.Equal(24, evaluation.GetProperty("expectedReadings").GetInt32());
        Assert.Equal(1, evaluation.GetProperty("unknownReadings").GetInt32());
        Assert.Equal(old, detail.GetProperty("replacesAlertId").GetGuid());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("replacedByAlertId").ValueKind);
        Assert.Equal(
            "Meter GW-HH-MAIN-01 used 16.0 kWh from 01:00 to 03:00 on 2026-07-01 (building time), 4× the usual 4.0 kWh "
            + "for those times and above the 5.0 kWh of the same slots' 90th percentiles. "
            + "This shows unusual consumption, not a confirmed fault.",
            detail.GetProperty("explanation").GetString());

        var previous = await client.GetFromJsonAsync<JsonElement>($"/v1/organizations/{harbor}/alerts/{old}");
        Assert.Equal(current, previous.GetProperty("replacedByAlertId").GetGuid());
        Assert.Equal("resolved", previous.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, previous.GetProperty("anomalySupersededAt").ValueKind);
    }

    [Fact]
    public void Explanation_ends_a_run_cut_at_midnight_at_2400_and_handles_nothing_expected()
    {
        var offset = TimeSpan.FromHours(2);
        var text = AlertText.Explain("GW-1", Day, new DateTimeOffset(2026, 7, 1, 22, 0, 0, offset),
            new DateTimeOffset(2026, 7, 2, 0, 0, 0, offset), 6.5m, 0m, 0.25m, AlertText.Ratio(6.5m, 0m));

        Assert.Null(AlertText.Ratio(6.5m, 0m));
        Assert.Equal(
            "Meter GW-1 used 6.5 kWh from 22:00 to 24:00 on 2026-07-01 (building time), while those times usually use "
            + "0.0 kWh and above the 0.25 kWh of the same slots' 90th percentiles. "
            + "This shows unusual consumption, not a confirmed fault.",
            text);
        Assert.Equal(2.67m, AlertText.Ratio(8m, 3m));
    }

    [Fact]
    public async Task Alerts_of_other_organizations_are_not_found_and_sign_in_is_required()
    {
        var (factory, harbor, lantern) = await StartAsync();
        await using var host = factory;
        var lanternAlert = await AddAlertAsync(factory, new("GW-LH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(4)));
        var harborAlert = await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(4)));
        var operatorClient = await SignInAsync(factory, "operator@gridwise.test");
        var admin = await SignInAsync(factory, "admin@gridwise.test");

        Assert.Equal(HttpStatusCode.NotFound, (await operatorClient.GetAsync($"/v1/organizations/{lantern}/alerts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await operatorClient.GetAsync($"/v1/organizations/{lantern}/alerts/{lanternAlert}")).StatusCode);
        // Through an organization the caller belongs to, another organization's alert does not exist either.
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.GetAsync($"/v1/organizations/{harbor}/alerts/{lanternAlert}")).StatusCode);
        Assert.Equal([harborAlert], (await ItemsAsync(admin, $"/v1/organizations/{harbor}/alerts")).Select(a => a.GetProperty("id").GetGuid()));
        Assert.Equal([lanternAlert], (await ItemsAsync(admin, $"/v1/organizations/{lantern}/alerts")).Select(a => a.GetProperty("id").GetGuid()));
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await factory.CreateClient().GetAsync($"/v1/organizations/{harbor}/alerts")).StatusCode);
    }

    [Theory]
    [InlineData("status=closed", "status")]
    [InlineData("severity=extreme", "severity")]
    [InlineData("kind=fault", "kind")]
    [InlineData("cursor=not-a-cursor", "cursor")]
    [InlineData("cursor=MTIzOmFiYw", "cursor")] // "123:abc"
    [InlineData("limit=0", "limit")]
    public async Task Invalid_filters_are_refused_by_field(string query, string field)
    {
        var (factory, harbor, _) = await StartAsync();
        await using var host = factory;
        var client = await SignInAsync(factory, "operator@gridwise.test");

        var response = await client.GetAsync($"/v1/organizations/{harbor}/alerts?{query}");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var fields = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("fields");
        Assert.True(fields.TryGetProperty(field, out _));
    }

    // Acknowledgment workflow (AC-05.30 to AC-05.32, AC-05.36).

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string harbor, Guid alert, string action, object body) =>
        client.PostAsJsonAsync($"/v1/organizations/{harbor}/alerts/{alert}/{action}", body);

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString()!;

    [Fact]
    public async Task Operators_acknowledge_then_resolve_an_alert_and_every_step_is_in_its_history()
    {
        var (factory, harbor, _) = await StartAsync();
        await using var host = factory;
        var alert = await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(5)));
        var olivia = await SignInAsync(factory, "operator@gridwise.test");
        var maya = await SignInAsync(factory, "manager@gridwise.test");

        var before = await olivia.GetFromJsonAsync<JsonElement>($"/v1/organizations/{harbor}/alerts/{alert}");
        Assert.Equal(1, before.GetProperty("version").GetInt32());
        Assert.Equal(["acknowledge", "resolve"], before.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(["raised"], before.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("type").GetString()));

        var acknowledged = await PostAsync(olivia, harbor, alert, "acknowledge", new { version = 1, note = "  Checking the boiler room.  " });
        Assert.Equal(HttpStatusCode.OK, acknowledged.StatusCode);
        var detail = await acknowledged.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("acknowledged", detail.GetProperty("status").GetString());
        Assert.Equal(2, detail.GetProperty("version").GetInt32());
        Assert.Equal("Olivia Operator", detail.GetProperty("acknowledgedBy").GetProperty("displayName").GetString());
        Assert.NotEqual(JsonValueKind.Null, detail.GetProperty("acknowledgedAt").ValueKind);
        Assert.Equal(["resolve"], detail.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        var step = detail.GetProperty("history")[1];
        Assert.Equal((2, "acknowledged", "Checking the boiler room."),
            (step.GetProperty("version").GetInt32(), step.GetProperty("type").GetString(), step.GetProperty("note").GetString()));
        Assert.Equal([alert], (await ItemsAsync(olivia, $"/v1/organizations/{harbor}/alerts?status=acknowledged"))
            .Select(a => a.GetProperty("id").GetGuid()));

        // Anyone in the organization can finish it; the note is required.
        var resolved = await PostAsync(maya, harbor, alert, "resolve",
            new { version = 2, resolution = "expected_usage", note = "Night cleaning crew,\r\nbooked in advance." });
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        detail = await resolved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(("resolved", "expected_usage", 3),
            (detail.GetProperty("status").GetString(), detail.GetProperty("resolution").GetString(), detail.GetProperty("version").GetInt32()));
        Assert.Equal("Maya Manager", detail.GetProperty("resolvedBy").GetProperty("displayName").GetString());
        Assert.Equal("Night cleaning crew,\nbooked in advance.", detail.GetProperty("resolutionNote").GetString());
        Assert.Equal("Olivia Operator", detail.GetProperty("acknowledgedBy").GetProperty("displayName").GetString());
        Assert.Empty(detail.GetProperty("allowedActions").EnumerateArray());
        Assert.Equal(["raised", "acknowledged", "resolved"],
            detail.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("type").GetString()));
        Assert.True(detail.GetProperty("resolvedAt").GetDateTimeOffset() >= detail.GetProperty("acknowledgedAt").GetDateTimeOffset());

        // Finished alerts cannot move again, whatever version is sent.
        Assert.Equal("invalid_transition", await ErrorCodeAsync(await PostAsync(olivia, harbor, alert, "acknowledge", new { version = 3 })));
        Assert.Equal("invalid_transition", await ErrorCodeAsync(
            await PostAsync(olivia, harbor, alert, "resolve", new { version = 3, resolution = "action_taken", note = "Again" })));
    }

    [Fact]
    public async Task A_change_from_an_old_version_is_refused_and_changes_nothing()
    {
        var (factory, harbor, _) = await StartAsync();
        await using var host = factory;
        var alert = await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(5)));
        var olivia = await SignInAsync(factory, "operator@gridwise.test");
        var arjun = await SignInAsync(factory, "analyst@gridwise.test");

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(olivia, harbor, alert, "acknowledge", new { version = 1 })).StatusCode);
        // A second tab that loaded version 1.
        var stale = await PostAsync(arjun, harbor, alert, "resolve", new { version = 1, resolution = "action_taken", note = "Fixed" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("stale_version", await ErrorCodeAsync(stale));
        var again = await PostAsync(arjun, harbor, alert, "acknowledge", new { version = 1 });
        Assert.Equal("stale_version", await ErrorCodeAsync(again));

        var detail = await olivia.GetFromJsonAsync<JsonElement>($"/v1/organizations/{harbor}/alerts/{alert}");
        Assert.Equal(("acknowledged", 2), (detail.GetProperty("status").GetString(), detail.GetProperty("version").GetInt32()));
        Assert.Equal(2, detail.GetProperty("history").GetArrayLength());

        // Acknowledging an acknowledged alert from its current version is a refused move, not a stale one.
        Assert.Equal("invalid_transition", await ErrorCodeAsync(await PostAsync(arjun, harbor, alert, "acknowledge", new { version = 2 })));
    }

    [Fact]
    public async Task Open_alerts_can_be_resolved_directly_but_superseded_ones_belong_to_the_worker()
    {
        var (factory, harbor, _) = await StartAsync();
        await using var host = factory;
        var open = await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(5)));
        var superseded = await AddAlertAsync(factory, new("GW-HH-HVAC-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(5), Resolved: true));
        var olivia = await SignInAsync(factory, "operator@gridwise.test");

        var resolved = await PostAsync(olivia, harbor, open, "resolve", new { version = 1, resolution = "action_taken", note = "Pump timer reset" });
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        var detail = await resolved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("acknowledgedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("acknowledgedBy").ValueKind);
        Assert.Equal(2, detail.GetProperty("version").GetInt32());

        foreach (var (action, body) in new (string, object)[]
        {
            ("acknowledge", new { version = 1 }),
            ("resolve", new { version = 1, resolution = "expected_usage", note = "Fine" }),
        })
        {
            var response = await PostAsync(olivia, harbor, superseded, action, body);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("invalid_transition", await ErrorCodeAsync(response));
        }
    }

    public static TheoryData<string, string, string> InvalidCommands => new()
    {
        { "acknowledge", "{}", "version" },
        { "acknowledge", """{"version":0}""", "version" },
        { "acknowledge", $$"""{"version":1,"note":"{{new string('x', 501)}}"}""", "note" },
        { "acknowledge", """{"version":1,"note":"bell\u0007"}""", "note" },
        { "resolve", """{"version":1,"resolution":"action_taken"}""", "note" },
        { "resolve", """{"version":1,"resolution":"action_taken","note":"   "}""", "note" },
        { "resolve", """{"version":1,"resolution":"superseded","note":"Mine now"}""", "resolution" },
        { "resolve", """{"version":1,"resolution":"ignored","note":"x"}""", "resolution" },
        { "resolve", """{"version":1,"note":"x"}""", "resolution" },
    };

    [Theory]
    [MemberData(nameof(InvalidCommands))]
    public async Task Invalid_commands_are_refused_by_field_before_anything_changes(string action, string json, string field)
    {
        var (factory, harbor, _) = await StartAsync();
        await using var host = factory;
        var alert = await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(5)));
        var client = await SignInAsync(factory, "operator@gridwise.test");

        var response = await client.PostAsync($"/v1/organizations/{harbor}/alerts/{alert}/{action}",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var fields = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("fields");
        Assert.True(fields.TryGetProperty(field, out _));
        var detail = await client.GetFromJsonAsync<JsonElement>($"/v1/organizations/{harbor}/alerts/{alert}");
        Assert.Equal(("open", 1), (detail.GetProperty("status").GetString(), detail.GetProperty("version").GetInt32()));
    }

    [Fact]
    public async Task Alerts_of_other_organizations_cannot_be_worked_and_sign_in_is_required()
    {
        var (factory, harbor, lantern) = await StartAsync();
        await using var host = factory;
        var lanternAlert = await AddAlertAsync(factory, new("GW-LH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(4)));
        var harborAlert = await AddAlertAsync(factory, new("GW-HH-MAIN-01", MadridDayStart.AddHours(1), MadridDayStart.AddHours(4)));
        var olivia = await SignInAsync(factory, "operator@gridwise.test");
        var admin = await SignInAsync(factory, "admin@gridwise.test");

        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(olivia, lantern, lanternAlert, "acknowledge", new { version = 1 })).StatusCode);
        // Through the caller's own organization, the other organization's alert does not exist.
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(admin, harbor, lanternAlert, "acknowledge", new { version = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(admin, harbor, lanternAlert, "resolve",
            new { version = 1, resolution = "action_taken", note = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await PostAsync(factory.CreateClient(), harbor, harborAlert, "acknowledge", new { version = 1 })).StatusCode);

        var untouched = await admin.GetFromJsonAsync<JsonElement>($"/v1/organizations/{lantern}/alerts/{lanternAlert}");
        Assert.Equal(("open", 1), (untouched.GetProperty("status").GetString(), untouched.GetProperty("version").GetInt32()));
    }

    [Fact]
    public void Notes_are_trimmed_with_unix_line_breaks_and_times_never_precede_the_raise()
    {
        var errors = new Dictionary<string, string[]>();
        Assert.Equal("a\nb\tc", AlertCommands.ReadNote("  a\r\nb\tc \n", required: true, errors));
        Assert.Null(AlertCommands.ReadNote(" \t ", required: false, errors));
        Assert.Empty(errors);
        Assert.Equal(new string('é', 500), AlertCommands.ReadNote(new string('é', 500), required: true, errors));
        Assert.Empty(errors);

        var raised = new DateTimeOffset(2026, 7, 2, 6, 0, 0, TimeSpan.Zero);
        Assert.Equal(raised, AlertCommands.NotBefore(raised.AddSeconds(-3), raised));
        Assert.Equal(raised.AddSeconds(3), AlertCommands.NotBefore(raised.AddSeconds(3), raised));
    }
}
