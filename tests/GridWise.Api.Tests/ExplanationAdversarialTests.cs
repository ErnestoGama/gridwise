using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GridWise.Api.Data;
using GridWise.Api.Explanations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace GridWise.Api.Tests;

/// <summary>
/// Model replies that try to slip past the evidence checks (AC-06.33 to
/// AC-06.36): citations that look like evidence IDs but are not, unknown
/// baseline slots presented as numbers, counts or times passed off as
/// energy, negative amounts, and what the API does with each.
/// </summary>
public sealed class ExplanationAdversarialTests
{
    private static readonly TimeSpan Madrid = TimeSpan.FromHours(2);

    // E1 anomaly 01:00–04:00 (32.0 / 8.0 / 10.0 kWh), E2 coverage (24/22/1/1),
    // E3 01:00 10.0 kWh, E4 02:00 11.0 kWh (both slots 2.5 / 3.25), E5 03:00 12.0 kWh with an unknown slot.
    private static IReadOnlyList<EvidenceItem> Evidence() => EvidenceBuilder.Build(new AlertFacts(
        "overnight_load", "high", new DateOnly(2026, 7, 1), "Europe/Madrid",
        new DateTimeOffset(2026, 7, 1, 1, 0, 0, Madrid), new DateTimeOffset(2026, 7, 1, 4, 0, 0, Madrid),
        3, 32m, 8m, 10m, 24, 22, 1, 1,
        Enumerable.Range(0, 3).Select(i => new ReadingFact(
            new DateTimeOffset(2026, 7, 1, 1 + i, 0, 0, Madrid), 10m + i, i == 2 ? null : 2.5m, i == 2 ? null : 3.25m)).ToList()));

    private static string Reply(string summary, params (string Text, string[] Evidence)[] points) =>
        JsonSerializer.Serialize(new { summary, points = points.Select(p => new { text = p.Text, evidence = p.Evidence }) });

    public static TheoryData<string, string> NotEvidenceIds => new()
    {
        { "\"e1\"", "unknown_evidence" },
        { "\" E1\"", "unknown_evidence" },
        { "\"E1 \"", "unknown_evidence" },
        { "\"E01\"", "unknown_evidence" },
        { "\"E0\"", "unknown_evidence" },
        { "\"E6\"", "unknown_evidence" },
        { "\"E1,E2\"", "unknown_evidence" },
        { "\"Ｅ1\"", "unknown_evidence" },
        { "\"\"", "unknown_evidence" },
        { "1", "wrong_type" },
        { "null", "wrong_type" },
        { "{\"id\":\"E1\"}", "wrong_type" },
    };

    [Theory]
    [MemberData(nameof(NotEvidenceIds))]
    public void Only_the_exact_ids_of_this_evidence_count_as_citations(string citation, string code)
    {
        var raw = $$"""{"summary":"High use.","points":[{"text":"High use overnight.","evidence":["E1",{{citation}}]}]}""";

        var result = ExplanationChecker.Check(raw, Evidence());

        Assert.False(result.Accepted);
        Assert.Equal([new ExplanationIssue(code, "$.points[0].evidence[1]")], result.Issues);
    }

    [Theory]
    [InlineData("\"E1\"", "wrong_type")]
    [InlineData("null", "missing_citation")]
    [InlineData("{}", "wrong_type")]
    public void Citations_must_be_a_list(string evidence, string code)
    {
        var raw = $$"""{"summary":"High use.","points":[{"text":"High use.","evidence":{{evidence}}}]}""";

        Assert.Equal([new ExplanationIssue(code, "$.points[0].evidence")], ExplanationChecker.Check(raw, Evidence()).Issues);
    }

    [Theory]
    // The slot of 03:00 is unknown: its "00" must not let the reply call the usual level zero.
    [InlineData("The usual upper level at 03:00 was 0 kWh.", "E5")]
    [InlineData("The usual level at 03:00 was 0.0 kWh.", "E5")]
    // Counts are not energy.
    [InlineData("Only 24 kWh were expected.", "E2")]
    [InlineData("The day had 22kWh compared.", "E2")]
    // Times and dates are not energy either.
    [InlineData("It used 2026 kWh on 1 July.", "E1")]
    // A number of the cited item, but with a time that item does not have.
    [InlineData("At 03:00 the reading was 10.0 kWh.", "E3")]
    [InlineData("It started at 3:00.", "E1")]
    // No evidence is negative.
    [InlineData("Usage changed by -32 kWh.", "E1")]
    [InlineData("Usage changed by −8.0 kWh.", "E1")]
    public void Numbers_that_change_meaning_are_refused(string text, string cited)
    {
        var result = ExplanationChecker.Check(Reply("Usage was high.", (text, [cited])), Evidence());

        Assert.Equal([new ExplanationIssue("uncited_number", "$.points[0].text")], result.Issues);
    }

    [Theory]
    [InlineData("The meter used 32 kWh from 1:00 to 04:00, against 8.0 kWh usually.", "E1")]
    [InlineData("It ran 01:00-04:00 at about 4 times the usual 8 kWh.", "E1")]
    [InlineData("At 01:00 it used 10.0 kWh, above the usual upper level of 3.25 kWh.", "E3")]
    [InlineData("At 03:00 it used 12 KWH, a time of day without enough history to judge.", "E5")]
    [InlineData("22 of 24 readings could be compared.", "E2")]
    public void Numbers_used_for_what_they_are_still_pass(string text, string cited)
    {
        var result = ExplanationChecker.Check(Reply("Usage was high.", (text, [cited])), Evidence());

        Assert.True(result.Accepted, string.Join(", ", result.Issues));
    }

    [Fact]
    public void The_summary_follows_the_same_number_rules_over_everything_the_points_cite()
    {
        var evidence = Evidence();
        var point = ("Usage was high from 01:00.", new[] { "E1" });

        Assert.True(ExplanationChecker.Check(Reply("It used 32 kWh, the usual being 8 kWh.", point), evidence).Accepted);
        Assert.Equal([new ExplanationIssue("uncited_number", "$.summary")],
            ExplanationChecker.Check(Reply("The usual level was 0 kWh.", point), evidence).Issues);
        Assert.Equal([new ExplanationIssue("uncited_number", "$.summary")],
            ExplanationChecker.Check(Reply("It peaked at 03:00.", point), evidence).Issues);
    }

    [Fact]
    public void Every_bad_point_is_reported_in_path_order_and_nothing_is_kept()
    {
        var raw = """
            {"points":[
              {"text":"Fine at 01:00.","evidence":["E1"]},
              {"text":"Call 555 1234 now.","evidence":["E1"]},
              "just text",
              {"text":"High.","evidence":["E7"],"confidence":0.9}
            ],"summary":"High use."}
            """;

        var result = ExplanationChecker.Check(raw, Evidence());

        Assert.Null(result.Content);
        Assert.Equal(
        [
            new ExplanationIssue("uncited_number", "$.points[1].text"),
            new ExplanationIssue("wrong_type", "$.points[2]"),
            new ExplanationIssue("unexpected_field", "$.points[3].confidence"),
            new ExplanationIssue("unknown_evidence", "$.points[3].evidence[0]"),
        ], result.Issues);
    }

    [Theory]
    [InlineData("""{"summary":"High.","points":[{"text":"High.","evidence":["E1"]}]} trailing""", "invalid_json")]
    [InlineData("""```json {"summary":"High.","points":[{"text":"High.","evidence":["E1"]}]} ```""", "invalid_json")]
    [InlineData("""{"summary":"High.","points":[[[[[[[[["E1"]]]]]]]]]}""", "invalid_json")]
    [InlineData("""{"summary":"High.","points":[{"text":"High.","evidence":["E1"]}],}""", "invalid_json")]
    [InlineData("\"High use overnight.\"", "not_an_object")]
    [InlineData("null", "not_an_object")]
    [InlineData("", "invalid_json")]
    public void Output_that_is_not_one_plain_JSON_object_is_refused_whole(string raw, string code)
    {
        Assert.Equal([new ExplanationIssue(code, "$")], ExplanationChecker.Check(raw, Evidence()).Issues);
    }

    [Fact]
    public async Task The_mock_reply_passes_for_every_reading_count_including_unknown_slots()
    {
        var model = new MockExplanationModel();
        foreach (var count in new[] { 1, 2, 5, 40, 96, 120 })
        {
            var facts = new AlertFacts(
                "high_consumption", "medium", new DateOnly(2026, 10, 25), "Europe/Madrid",
                new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.FromHours(2)),
                new DateTimeOffset(2026, 10, 26, 0, 0, 0, TimeSpan.FromHours(1)),
                count, 41.75m, 0m, 0m, 100, 90, 6, 4,
                Enumerable.Range(0, count).Select(i => new ReadingFact(
                    new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.FromHours(2)).AddMinutes(15 * i),
                    0.5m + i % 7, i % 3 == 0 ? null : 0.25m, i % 3 == 0 ? null : 0.4m)).ToList());
            var evidence = EvidenceBuilder.Build(facts);
            var reply = await model.CompleteAsync(ExplanationPrompts.Build(evidence), CancellationToken.None);

            var result = ExplanationChecker.Check(reply.Text, evidence);
            Assert.True(result.Accepted, $"{count} readings: {string.Join(", ", result.Issues)}");
        }
    }

    // ---- Through the API ----

    public static TheoryData<string, string> RefusedReplies => new()
    {
        { """{"summary":"High use.","points":[{"text":"It used 32.5 kWh.","evidence":["e1"]}]}""", "unknown_evidence at $.points[0].evidence[0]" },
        { """{"summary":"High use.","points":[{"text":"The usual level at 03:00 was 0 kWh.","evidence":["E5"]}]}""", "uncited_number at $.points[0].text" },
        { """{"summary":"High use.","points":[{"text":"High use.","evidence":["E1"]}],"status":"approved"}""", "unexpected_field at $.status" },
        { "I cannot help with that.", "invalid_json at $" },
    };

    [Theory]
    [MemberData(nameof(RefusedReplies))]
    public async Task Refused_replies_are_502_store_nothing_and_never_reach_the_log(string reply, string issue)
    {
        var logs = new CapturingLoggerProvider();
        var factory = new ApiFactory
        {
            ConfigureServices = s =>
            {
                s.RemoveAll<IExplanationModel>();
                s.AddSingleton<IExplanationModel>(new ScriptedModel(reply));
                s.AddSingleton<ILoggerProvider>(logs);
            },
        };
        await factory.InitializeAsync();
        await using var host = factory;
        var (harbor, alertId) = await AddHarborAlertAsync(factory);
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/v1/auth/login",
            new { email = "operator@gridwise.test", password = ApiFactory.Password })).StatusCode);
        var url = $"/v1/organizations/{harbor}/alerts/{alertId}/explanations";

        var response = await client.PostAsync(url, null);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal("model_output_invalid", error.GetProperty("code").GetString());
        Assert.Contains(issue, error.GetProperty("fields").GetProperty("output").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain(reply, await response.Content.ReadAsStringAsync());
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("items").EnumerateArray());
        using (var scope = factory.Services.CreateScope())
        {
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<GridWiseDbContext>().AlertExplanations.CountAsync());
        }
        Assert.Contains(logs.Messages, m => m.Contains("refused", StringComparison.Ordinal) && m.Contains(issue, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, m => m.Contains(reply, StringComparison.Ordinal));
    }

    /// <summary>The alert of <see cref="ExplanationApiTests"/>: Harbor Hall, four readings 01:00–05:00, slot E3–E6 known.</summary>
    private static async Task<(string Harbor, Guid AlertId)> AddHarborAlertAsync(ApiFactory factory)
    {
        var alertId = await ExplanationApiTests.AddAlertAsync(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GridWiseDbContext>();
        // Make 03:00 a slot without statistics, so E5 says "unknown".
        var slot = await db.MeterBaselineSlots.SingleAsync(s => s.SlotMinute == 180);
        db.MeterBaselineSlots.Remove(slot);
        await db.SaveChangesAsync();
        var harbor = await db.Organizations.Where(o => o.Slug == "harbor-demo").Select(o => o.Id).SingleAsync();
        return (harbor.ToString(), alertId);
    }

    private sealed class ScriptedModel(string reply) : IExplanationModel
    {
        public string Name => "scripted";
        public string Version => "1";

        public Task<ModelReply> CompleteAsync(ExplanationPrompt prompt, CancellationToken ct) =>
            Task.FromResult(new ModelReply(reply, 10, 10));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> messages = new();

        public IEnumerable<string> Messages => messages;

        public ILogger CreateLogger(string categoryName) => new Logger(messages);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception));
        }
    }
}
