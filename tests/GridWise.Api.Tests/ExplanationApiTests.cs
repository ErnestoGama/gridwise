using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GridWise.Api.Alerts;
using GridWise.Api.Analytics;
using GridWise.Api.Data;
using GridWise.Api.Explanations;
using GridWise.Api.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GridWise.Api.Tests;

/// <summary>
/// Drafted alert explanations through the API (AC-06.27 to AC-06.32): an
/// alert of Harbor Hall (Madrid) with four hourly readings from 01:00 to
/// 05:00 on Wednesday 1 July 2026 and the weekday baseline slots they were
/// compared with.
/// </summary>
public sealed class ExplanationApiTests
{
    // 1 July starts at 22:00 UTC on 30 June in Madrid (CEST, +02:00).
    private static readonly DateTimeOffset DayStart = new(2026, 6, 30, 22, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Raised = new(2026, 7, 2, 6, 0, 0, TimeSpan.Zero);

    private sealed record Seeded(ApiFactory Factory, string Harbor, string Lantern);

    private static async Task<Seeded> StartAsync(Action<IServiceCollection>? services = null)
    {
        var factory = new ApiFactory { ConfigureServices = services };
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

    /// <summary>Baseline, evaluation, anomaly, alert and readings the way the worker and ingestion store them.</summary>
    internal static async Task<Guid> AddAlertAsync(ApiFactory factory, string serial = "GW-HH-MAIN-01")
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GridWiseDbContext>();
        var meter = await db.Meters.Include(m => m.Building).SingleAsync(m => m.Serial == serial);
        var baseline = new MeterBaseline
        {
            OrganizationId = meter.OrganizationId,
            MeterId = meter.Id,
            TimeZone = meter.Building.TimeZone,
            IntervalMinutes = 60,
            WindowStart = DayStart.AddDays(-28),
            WindowEnd = DayStart,
            RuleVersion = 1,
            ExpectedReadings = 672,
            UsedReadings = 672,
            SourceDigest = new string('a', 64),
        };
        foreach (var hour in new[] { 1, 2, 3, 4 })
        {
            baseline.Slots.Add(new MeterBaselineSlot
            {
                DayType = "weekday",
                SlotMinute = hour * 60,
                SampleCount = 20,
                MedianKwh = 2m,
                P10Kwh = 1.5m,
                P90Kwh = 2.5m,
            });
        }
        var evaluation = new AnomalyEvaluation
        {
            OrganizationId = meter.OrganizationId,
            MeterId = meter.Id,
            LocalDate = new DateOnly(2026, 7, 1),
            RuleVersion = 1,
            BaselineId = baseline.Id,
            TimeZone = meter.Building.TimeZone,
            DayStart = DayStart,
            DayEnd = DayStart.AddDays(1),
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
            Kind = "overnight_load",
            Severity = "high",
            RuleVersion = 1,
            LocalDate = new DateOnly(2026, 7, 1),
            StartsAt = DayStart.AddHours(1),
            EndsAt = DayStart.AddHours(5),
            ReadingCount = 4,
            ObservedKwh = 32.5m,
            ExpectedKwh = 8m,
            UpperKwh = 10m,
            DetectedAt = Raised,
        };
        var alert = new Alert
        {
            OrganizationId = meter.OrganizationId,
            MeterId = meter.Id,
            AnomalyId = anomaly.Id,
            Status = AlertRules.Open,
            RaisedAt = Raised,
        };
        db.AddRange(baseline, evaluation, anomaly, alert);
        db.MeterReadings.AddRange(new[] { 8m, 8m, 9.5m, 7m }.Select((kwh, i) => new MeterReading
        {
            OrganizationId = meter.OrganizationId,
            MeterId = meter.Id,
            ReadingStart = DayStart.AddHours(1 + i),
            Sequence = 1000 + i,
            EnergyKwh = kwh,
        }));
        // Outside the anomaly: never part of the evidence.
        db.MeterReadings.Add(new MeterReading
        {
            OrganizationId = meter.OrganizationId,
            MeterId = meter.Id,
            ReadingStart = DayStart.AddHours(5),
            Sequence = 1004,
            EnergyKwh = 99m,
        });
        await db.SaveChangesAsync();
        return alert.Id;
    }

    private static async Task<int> CountAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GridWiseDbContext>().AlertExplanations.CountAsync();
    }

    private static void UseModel(IServiceCollection services, IExplanationModel model)
    {
        services.RemoveAll<IExplanationModel>();
        services.AddSingleton(model);
    }

    [Fact]
    public async Task Operators_get_a_cited_draft_built_from_the_alert_readings_and_the_same_evidence_reuses_it()
    {
        var (factory, harbor, _) = await StartAsync();
        await using var host = factory;
        var alertId = await AddAlertAsync(factory);
        var client = await SignInAsync(factory, "operator@gridwise.test");
        var url = $"/v1/organizations/{harbor}/alerts/{alertId}/explanations";

        var response = await client.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("created").GetBoolean());
        var draft = body.GetProperty("explanation");
        var id = draft.GetProperty("id").GetGuid();
        Assert.Equal(response.Headers.Location!.ToString(), $"{url}/{id}");
        Assert.Equal("draft", draft.GetProperty("status").GetString());
        Assert.Equal("mock-explainer", draft.GetProperty("model").GetProperty("name").GetString());
        Assert.Equal("alert-explanation.v1", draft.GetProperty("promptVersion").GetString());
        Assert.Equal("Olivia Operator", draft.GetProperty("requestedBy").GetProperty("displayName").GetString());
        Assert.Contains("not a confirmed fault", draft.GetProperty("caveat").GetString());

        var evidence = draft.GetProperty("evidence").EnumerateArray().ToList();
        Assert.Equal(["E1", "E2", "E3", "E4", "E5", "E6"], evidence.Select(e => e.GetProperty("id").GetString()));
        Assert.Equal("01:00", evidence[0].GetProperty("values").GetProperty("local_start").GetString());
        Assert.Equal("05:00", evidence[0].GetProperty("values").GetProperty("local_end").GetString());
        Assert.Equal("4.06", evidence[0].GetProperty("values").GetProperty("ratio_to_expected").GetString());
        Assert.Equal(["8.0", "8.0", "9.5", "7.0"],
            evidence.Skip(2).Select(e => e.GetProperty("values").GetProperty("energy_kwh").GetString()));
        Assert.All(evidence.Skip(2), e => Assert.Equal("2.5", e.GetProperty("values").GetProperty("slot_p90_kwh").GetString()));

        var points = draft.GetProperty("points").EnumerateArray().ToList();
        Assert.Equal(3, points.Count);
        Assert.Equal("The highest reading was 9.5 kWh at 03:00, against a usual upper level of 2.5 kWh for that time of day.",
            points[1].GetProperty("text").GetString());
        Assert.Equal(["E5"], points[1].GetProperty("evidence").EnumerateArray().Select(e => e.GetString()));
        Assert.Matches("^[0-9a-f]{64}$", draft.GetProperty("evidenceDigest").GetString());

        // Same evidence, model and prompt: the stored draft, no second model call.
        var again = await client.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var againBody = await again.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(againBody.GetProperty("created").GetBoolean());
        Assert.Equal(id, againBody.GetProperty("explanation").GetProperty("id").GetGuid());
        Assert.Equal(1, await CountAsync(factory));

        var list = await client.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal([id], list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        var detail = await client.GetFromJsonAsync<JsonElement>($"{url}/{id}");
        Assert.Equal(draft.GetRawText(), detail.GetRawText());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{url}/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Outsiders_and_other_organizations_alerts_get_404_and_anonymous_callers_401()
    {
        var (factory, harbor, lantern) = await StartAsync();
        await using var host = factory;
        var lanternAlert = await AddAlertAsync(factory, "GW-LH-MAIN-01");
        var harborOperator = await SignInAsync(factory, "operator@gridwise.test");

        Assert.Equal(HttpStatusCode.NotFound,
            (await harborOperator.PostAsync($"/v1/organizations/{harbor}/alerts/{lanternAlert}/explanations", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await harborOperator.PostAsync($"/v1/organizations/{lantern}/alerts/{lanternAlert}/explanations", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await harborOperator.GetAsync($"/v1/organizations/{harbor}/alerts/{lanternAlert}/explanations")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await factory.CreateClient().PostAsync($"/v1/organizations/{lantern}/alerts/{lanternAlert}/explanations", null)).StatusCode);
        Assert.Equal(0, await CountAsync(factory));
    }

    [Fact]
    public async Task A_switched_off_or_failing_model_is_503_and_stores_nothing()
    {
        var (factory, harbor, _) = await StartAsync(s => UseModel(s, new DisabledExplanationModel()));
        await using var host = factory;
        var alertId = await AddAlertAsync(factory);
        var client = await SignInAsync(factory, "operator@gridwise.test");

        var response = await client.PostAsync($"/v1/organizations/{harbor}/alerts/{alertId}/explanations", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal("model_unavailable", error.GetProperty("code").GetString());
        Assert.Equal(0, await CountAsync(factory));
    }

    [Fact]
    public async Task Output_citing_unknown_evidence_is_502_with_the_issue_codes_and_stores_nothing()
    {
        var reply = """{"summary":"High use.","points":[{"text":"It used 32.5 kWh.","evidence":["E99"]}]}""";
        var (factory, harbor, _) = await StartAsync(s => UseModel(s, new ScriptedModel(reply)));
        await using var host = factory;
        var alertId = await AddAlertAsync(factory);
        var client = await SignInAsync(factory, "operator@gridwise.test");

        var response = await client.PostAsync($"/v1/organizations/{harbor}/alerts/{alertId}/explanations", null);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal("model_output_invalid", error.GetProperty("code").GetString());
        Assert.Equal(["unknown_evidence at $.points[0].evidence[0]"],
            error.GetProperty("fields").GetProperty("output").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(0, await CountAsync(factory));
    }

    [Fact]
    public async Task New_evidence_asks_the_model_again_until_the_daily_token_budget_is_used()
    {
        var (factory, harbor, _) = await StartAsync(s => s.Configure<ExplanationOptions>(o => o.DailyTokenBudget = 1));
        await using var host = factory;
        var alertId = await AddAlertAsync(factory);
        var client = await SignInAsync(factory, "analyst@gridwise.test");
        var url = $"/v1/organizations/{harbor}/alerts/{alertId}/explanations";

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync(url, null)).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            // A recomputed baseline slot changes the evidence and its digest.
            var db = scope.ServiceProvider.GetRequiredService<GridWiseDbContext>();
            var slot = await db.MeterBaselineSlots.FirstAsync(s => s.SlotMinute == 60);
            slot.P90Kwh = 3m;
            await db.SaveChangesAsync();
        }

        var refused = await client.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("budget_exceeded",
            (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(1, await CountAsync(factory));
    }

    private sealed class ScriptedModel(string reply) : IExplanationModel
    {
        public string Name => "scripted";
        public string Version => "1";

        public Task<ModelReply> CompleteAsync(ExplanationPrompt prompt, CancellationToken ct) =>
            Task.FromResult(new ModelReply(reply, 10, 10));
    }
}
