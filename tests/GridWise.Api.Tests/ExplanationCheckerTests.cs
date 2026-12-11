using System.Text.Json;
using GridWise.Api.Explanations;

namespace GridWise.Api.Tests;

/// <summary>Evidence building and the checks every model reply passes (AC-06.23 to AC-06.26).</summary>
public sealed class ExplanationCheckerTests
{
    private static readonly TimeSpan Madrid = TimeSpan.FromHours(2);

    private static AlertFacts Facts(int readings = 3) => new(
        "overnight_load", "high", new DateOnly(2026, 7, 1), "Europe/Madrid",
        new DateTimeOffset(2026, 7, 1, 1, 0, 0, Madrid), new DateTimeOffset(2026, 7, 1, 1 + readings, 0, 0, Madrid),
        readings, 32m, 8m, 10m, 24, 22, 1, 1,
        Enumerable.Range(0, readings).Select(i => new ReadingFact(
            new DateTimeOffset(2026, 7, 1, 1 + i, 0, 0, Madrid), 10m + i, i == 2 ? null : 2.5m, i == 2 ? null : 3.25m)).ToList());

    private static string Reply(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public void Evidence_is_numbered_deterministic_and_marks_unknown_slots()
    {
        var evidence = EvidenceBuilder.Build(Facts());

        Assert.Equal(["E1", "E2", "E3", "E4", "E5"], evidence.Select(e => e.Id));
        Assert.Equal("01:00", evidence[0].Values["local_start"]);
        Assert.Equal("04:00", evidence[0].Values["local_end"]);
        Assert.Equal("4", evidence[0].Values["ratio_to_expected"]);
        Assert.Equal("12.0", evidence[4].Values["energy_kwh"]);
        Assert.Equal("unknown", evidence[4].Values["slot_p90_kwh"]);
        Assert.Equal("3.25", evidence[2].Values["slot_p90_kwh"]);

        var json = EvidenceBuilder.ToJson(evidence);
        Assert.Equal(json, EvidenceBuilder.ToJson(EvidenceBuilder.Build(Facts())));
        Assert.Equal(json, EvidenceBuilder.ToJson(EvidenceBuilder.FromJson(json)));
        Assert.Matches("^[0-9a-f]{64}$", EvidenceBuilder.Digest(json));
        Assert.NotEqual(EvidenceBuilder.Digest(json), EvidenceBuilder.Digest(EvidenceBuilder.ToJson(EvidenceBuilder.Build(Facts(4)))));
    }

    [Fact]
    public void Long_anomalies_keep_the_first_readings_and_say_how_many_were_left_out()
    {
        var facts = Facts() with
        {
            Readings = Enumerable.Range(0, 100).Select(i => new ReadingFact(
                new DateTimeOffset(2026, 7, 1, 0, 0, 0, Madrid).AddMinutes(5 * i), 1m, null, null)).ToList(),
        };
        var evidence = EvidenceBuilder.Build(facts);

        Assert.Equal(2 + ExplanationRules.MaxReadingEvidence, evidence.Count);
        Assert.Equal("4", evidence[1].Values["readings_left_out"]);
    }

    [Fact]
    public async Task The_mock_model_writes_a_reply_that_passes_the_checks()
    {
        var evidence = EvidenceBuilder.Build(Facts());
        var model = new MockExplanationModel();
        var reply = await model.CompleteAsync(ExplanationPrompts.Build(evidence), CancellationToken.None);
        var again = await model.CompleteAsync(ExplanationPrompts.Build(evidence), CancellationToken.None);

        Assert.Equal(reply, again);
        var result = ExplanationChecker.Check(reply.Text, evidence);
        Assert.True(result.Accepted, string.Join(", ", result.Issues));
        Assert.Equal(3, result.Content!.Points.Count);
        Assert.Equal(["E5"], result.Content.Points[1].Evidence);
        Assert.Contains("12.0 kWh at 03:00", result.Content.Points[1].Text);
        Assert.True(reply.InputTokens > 0 && reply.OutputTokens > 0);
    }

    [Fact]
    public void Numbers_must_come_from_the_evidence_a_point_cites()
    {
        var evidence = EvidenceBuilder.Build(Facts());

        var cited = ExplanationChecker.Check(Reply(new
        {
            summary = "Usage was high overnight.",
            points = new[] { new { text = "It used 32 kWh against 8.00 kWh from 01:00.", evidence = new[] { "E1" } } },
        }), evidence);
        Assert.True(cited.Accepted);

        var wrongSource = ExplanationChecker.Check(Reply(new
        {
            summary = "Usage was high overnight.",
            points = new[] { new { text = "Only 22 readings could be compared.", evidence = new[] { "E1" } } },
        }), evidence);
        Assert.Equal([new ExplanationIssue("uncited_number", "$.points[0].text")], wrongSource.Issues);

        var summaryNumber = ExplanationChecker.Check(Reply(new
        {
            summary = "Usage was 45 kWh.",
            points = new[] { new { text = "Usage was high.", evidence = new[] { "E1" } } },
        }), evidence);
        Assert.Equal([new ExplanationIssue("uncited_number", "$.summary")], summaryNumber.Issues);
    }

    [Theory]
    [InlineData("not json", "invalid_json", "$")]
    [InlineData("[1]", "not_an_object", "$")]
    [InlineData("{\"summary\":\"High.\"}", "missing", "$.points")]
    [InlineData("{\"summary\":\"High.\",\"points\":[]}", "missing", "$.points")]
    [InlineData("{\"summary\":\"High.\",\"points\":[{\"text\":\"High.\",\"evidence\":[\"E9\"]}]}", "unknown_evidence", "$.points[0].evidence[0]")]
    [InlineData("{\"summary\":\"High.\",\"points\":[{\"text\":\"High.\",\"evidence\":[]}]}", "missing_citation", "$.points[0].evidence")]
    [InlineData("{\"summary\":\"High.\",\"points\":[{\"text\":\"High.\"}]}", "missing_citation", "$.points[0].evidence")]
    [InlineData("{\"summary\":\"High.\",\"points\":[{\"text\":\"High.\",\"evidence\":[\"E1\",\"E1\"]}]}", "duplicate_citation", "$.points[0].evidence[1]")]
    [InlineData("{\"summary\":\"High.\",\"action\":\"shut down\",\"points\":[{\"text\":\"High.\",\"evidence\":[\"E1\"]}]}", "unexpected_field", "$.action")]
    [InlineData("{\"summary\":\"High.\",\"summary\":\"Low.\",\"points\":[{\"text\":\"High.\",\"evidence\":[\"E1\"]}]}", "duplicate_field", "$.summary")]
    [InlineData("{\"summary\":\"See https://example.test\",\"points\":[{\"text\":\"High.\",\"evidence\":[\"E1\"]}]}", "link_not_allowed", "$.summary")]
    [InlineData("{\"summary\":\"High\\u200b.\",\"points\":[{\"text\":\"High.\",\"evidence\":[\"E1\"]}]}", "invalid_text", "$.summary")]
    [InlineData("{\"summary\":\"High.\",\"points\":[{\"text\":\"Used ٣٢ kWh.\",\"evidence\":[\"E1\"]}]}", "invalid_text", "$.points[0].text")]
    [InlineData("{\"summary\":7,\"points\":[{\"text\":\"High.\",\"evidence\":[\"E1\"]}]}", "wrong_type", "$.summary")]
    public void Malformed_replies_are_refused_with_a_code_and_path(string raw, string code, string path)
    {
        var result = ExplanationChecker.Check(raw, EvidenceBuilder.Build(Facts()));

        Assert.False(result.Accepted);
        Assert.Contains(new ExplanationIssue(code, path), result.Issues);
    }

    [Fact]
    public void Size_limits_are_enforced()
    {
        var evidence = EvidenceBuilder.Build(Facts());
        var point = new { text = "High.", evidence = new[] { "E1" } };

        Assert.Equal("too_many_points", ExplanationChecker.Check(
            Reply(new { summary = "High.", points = Enumerable.Repeat(point, 7) }), evidence).Issues.Single().Code);
        Assert.Equal("too_many_citations", ExplanationChecker.Check(Reply(new
        {
            summary = "High.",
            points = new[] { new { text = "High.", evidence = new[] { "E1", "E2", "E3", "E4", "E5", "E1" } } },
        }), evidence).Issues.Single().Code);
        Assert.Equal("text_too_long", ExplanationChecker.Check(
            Reply(new { summary = new string('a', 401), points = new[] { point } }), evidence).Issues.Single().Code);
        Assert.Equal("output_too_long", ExplanationChecker.Check(new string(' ', 8001), evidence).Issues.Single().Code);
    }
}
