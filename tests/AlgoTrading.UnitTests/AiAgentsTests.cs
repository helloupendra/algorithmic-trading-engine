using System.Text.Json;
using System.Text.Json.Nodes;
using AlgoTrading.Api.Services.AiAgents;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Ai;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static AlgoTrading.UnitTests.AiTestKit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The Phase 3 agents the desk runs on its own: when each one's work is due,
/// how its answer is checked before it becomes a report, and the scheduler
/// that runs them.
/// </summary>
public class AiAgentsTests
{
    // Wednesday 30 Sep 2026, in IST.
    internal static DateTime Ist(int hour, int minute) => IstTime.FromIst(new DateTime(2026, 9, 30, hour, minute, 0));

    // ---------- the trade reviewer: when a run is due ----------

    [Theory]
    [InlineData(15, 40, false)] // stopped 15:31, but before 15:45
    [InlineData(15, 46, true)]
    public async Task An_NSE_run_is_reviewed_after_15_45(int hour, int minute, bool due)
    {
        var ai = BuildOn();
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));

        long? next = await Reviewer(ai).NextDueAsync(Ist(hour, minute), CancellationToken.None);

        Assert.Equal(due ? runId : null, next);
    }

    [Fact]
    public async Task A_run_is_reviewed_only_once_it_has_been_stopped_ten_minutes()
    {
        var ai = BuildOn();
        long runId = SeedRun(ai, stoppedAt: Ist(23, 31), started: Ist(9, 0));
        var reviewer = Reviewer(ai);

        Assert.Null(await reviewer.NextDueAsync(Ist(23, 35), CancellationToken.None));
        Assert.Equal(runId, await reviewer.NextDueAsync(Ist(23, 42), CancellationToken.None));
    }

    [Fact]
    public async Task Manual_books_alert_runs_and_running_runs_are_not_reviewed()
    {
        var ai = BuildOn();
        SeedRun(ai, stoppedAt: Ist(15, 31), strategy: "Manual");
        SeedRun(ai, stoppedAt: Ist(15, 31), parameters: """{"role":"alerts"}""");
        SeedRun(ai, stoppedAt: null, status: "Running");

        Assert.Null(await Reviewer(ai).NextDueAsync(Ist(16, 0), CancellationToken.None));
    }

    [Fact]
    public async Task A_failed_review_is_tried_again_later_and_given_up_after_three_tries()
    {
        var ai = BuildOn();
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));
        ai.Db.AiReports.Add(new AiReport
        {
            AgentKey = AiCatalog.TradeReviewer, SubjectType = AiReportSubject.Run, SubjectId = runId.ToString(),
            Status = AiReportStatus.Failed, Attempts = 1, CreatedUtc = DateTime.UtcNow.AddHours(-1), UpdatedUtc = DateTime.UtcNow.AddHours(-1),
        });
        await ai.Db.SaveChangesAsync();
        var reviewer = Reviewer(ai);

        Assert.Equal(runId, await reviewer.NextDueAsync(Ist(16, 0), CancellationToken.None));

        var report = await ai.Db.AiReports.SingleAsync();
        report.Attempts = 3;
        await ai.Db.SaveChangesAsync();
        Assert.Null(await reviewer.NextDueAsync(Ist(16, 0), CancellationToken.None));
    }

    [Fact]
    public async Task A_refusal_by_the_desk_s_own_rate_limit_is_not_a_try_and_waits_for_the_retry_window()
    {
        var ai = BuildOn(Settings(s => s.MaxConcurrent = 1));
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));
        var clock = new Clock(Ist(15, 46));
        var reviewer = Reviewer(ai, clock);
        // A busy hour: another call holds the desk's only slot through four retry windows.
        var (busy, _) = ai.Limiter.TryAcquire("upendra");

        for (int i = 0; i < 4; i++)
        {
            Assert.True(await reviewer.RunOnceAsync(clock.Now, CancellationToken.None));
            var waiting = await ai.Db.AiReports.AsNoTracking().SingleAsync();
            Assert.Equal((AiReportStatus.Failed, 0), (waiting.Status, waiting.Attempts));
            Assert.Contains("not counted as a try", waiting.Error);

            // Not tried again the next minute: the 15-minute retry window, as for any failed try.
            clock.Now += TimeSpan.FromMinutes(1);
            Assert.Null(await reviewer.NextDueAsync(clock.Now, CancellationToken.None));
            clock.Now += AiReportWriter.RetryAfter;
            Assert.Equal(runId, await reviewer.NextDueAsync(clock.Now, CancellationToken.None));
        }

        Assert.Empty(ai.Provider.Requests);
        busy!.Dispose();
        ai.Provider.On(Judge1, Answer("""{"verdict":"followed","title":"Kept its rules","journal":"Fine."}"""));
        Assert.True(await reviewer.RunOnceAsync(clock.Now, CancellationToken.None));
        var report = await ai.Db.AiReports.AsNoTracking().SingleAsync();
        Assert.Equal((AiReportStatus.Ok, 1), (report.Status, report.Attempts));
    }

    [Fact]
    public async Task Every_model_refusing_for_capacity_is_not_a_try_but_any_other_failure_is()
    {
        var ai = BuildOn();
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));
        var clock = new Clock(Ist(15, 46));
        var reviewer = Reviewer(ai, clock);
        foreach (var model in new[] { Judge1, Judge2, Judge3 })
        {
            ai.Provider.On(model, Enumerable.Repeat(Script.Status(429, """{"detail":"Too many requests"}"""), 4).ToArray());
        }

        // The provider's 429 on every model, four times: more than the three tries a run gets, and still due.
        for (int i = 0; i < 4; i++)
        {
            Assert.True(await reviewer.RunOnceAsync(clock.Now, CancellationToken.None));
            Assert.Equal(0, (await ai.Db.AiReports.AsNoTracking().SingleAsync()).Attempts);
            clock.Now += AiReportWriter.RetryAfter;
        }

        Assert.Equal(runId, await reviewer.NextDueAsync(clock.Now, CancellationToken.None));

        // A model that fails for another reason (no script: a 500) is a try, as before.
        Assert.True(await reviewer.RunOnceAsync(clock.Now, CancellationToken.None));
        var failed = await ai.Db.AiReports.AsNoTracking().SingleAsync();
        Assert.Equal((AiReportStatus.Failed, 1), (failed.Status, failed.Attempts));
    }

    [Fact]
    public void A_call_is_a_capacity_refusal_only_when_the_limit_or_every_failed_model_turned_it_away()
    {
        AiAskResult Result(string outcome, int? refusal, params AiAttempt[] attempts) =>
            new(1, outcome, string.Empty, string.Empty, string.Empty, 0, string.Empty, null, attempts, "x", refusal);

        Assert.True(AiGateway.IsCapacityRefusal(Result(AiCallOutcome.Refused, 429)));
        Assert.False(AiGateway.IsCapacityRefusal(Result(AiCallOutcome.Refused, 409)));
        Assert.False(AiGateway.IsCapacityRefusal(Result(AiCallOutcome.Refused, 503)));
        Assert.True(AiGateway.IsCapacityRefusal(Result(AiCallOutcome.Failed, null,
            new AiAttempt(Judge1, "http 429: Too many requests", 0.2, 429), new AiAttempt(Judge2, "http 503", 0.1, 503))));
        // A tools round that went fine, then a round every model refused for capacity.
        Assert.True(AiGateway.IsCapacityRefusal(Result(AiCallOutcome.Failed, null,
            new AiAttempt(Judge1, "ok", 3, 200, 1), new AiAttempt(Judge1, "model overloaded", 0.3, null, 2))));
        Assert.False(AiGateway.IsCapacityRefusal(Result(AiCallOutcome.Failed, null,
            new AiAttempt(Judge1, "http 429", 0.2, 429), new AiAttempt(Judge2, "timeout", 90, null))));
        Assert.False(AiGateway.IsCapacityRefusal(Result(AiCallOutcome.Failed, null)));
        Assert.False(AiGateway.IsCapacityRefusal(Result(AiCallOutcome.Ok, null, new AiAttempt(Judge1, "ok", 1, 200))));
    }

    // ---------- the trade reviewer: the review ----------

    [Fact]
    public async Task A_review_hands_the_model_the_run_and_its_spec_and_keeps_its_verdict()
    {
        var ai = BuildOn(tools: [new FakeTool(AiToolNames.Run, _ => new { run = new { runId = 1, strategy = "Ghost" }, pnl = new { net = -3672.5 } }),
            new FakeTool(AiToolNames.StrategySpec, _ => new { name = "Ghost", spec = "Sell the straddle at 09:20; stop at -3,500." })]);
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));
        ai.Provider.On(Judge1, Answer("""
            ```json
            {"verdict":"followed","title":"Run lost ₹3,672 but kept its stop","followed":["entry at 09:20","overall stop at -3,500"],
             "deviations":[],"staleFills":1,"marketContext":"NIFTY rallied 0.8%.","lesson":"Test a wider stop on trend days.",
             "journal":"The straddle was sold on time and stopped by its rule."}
            ```
            """));

        var report = await Reviewer(ai).RunForAsync(runId.ToString(), CancellationToken.None);

        Assert.Equal(AiReportStatus.Ok, report!.Status);
        Assert.Equal("Run lost ₹3,672 but kept its stop", report.Title);
        Assert.Contains("followed the spec", report.Body);
        Assert.Contains("Fills at a stale quote:** 1", report.Body);
        Assert.Equal("followed", JsonNode.Parse(report.DataJson)!["verdict"]!.GetValue<string>());
        var sent = ai.Provider.Requests.Single().Body;
        Assert.Contains("Sell the straddle at 09:20", sent);
        Assert.Contains("-3672.5", sent);
        var call = await ai.Db.AiCalls.SingleAsync();
        Assert.Equal("schedule", call.Source);
        Assert.Equal(AiCatalog.TradeReviewer, call.RequestedBy);
    }

    [Fact]
    public async Task A_review_not_in_the_asked_shape_is_kept_as_invalid_with_its_text()
    {
        var ai = BuildOn();
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));
        ai.Provider.On(Judge1, Answer("The run lost money because the market went up."));

        var report = await Reviewer(ai).RunForAsync(runId.ToString(), CancellationToken.None);

        Assert.Equal(AiReportStatus.Invalid, report!.Status);
        Assert.Equal("The run lost money because the market went up.", report.Body);
    }

    [Theory]
    [InlineData("deviated", "deviated", "Entered at 09:47, not 09:20")]
    [InlineData("followed", "unclear", "Reviews disagree: Entered at 09:47, not 09:20")]
    [InlineData("unclear", "unclear", "Reviews disagree: Entered at 09:47, not 09:20")]
    public async Task A_deviation_is_kept_only_when_a_second_review_finds_it_too(string second, string verdict, string title)
    {
        var ai = BuildOn();
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));
        ai.Provider.On(Judge1,
            Answer("""{"verdict":"deviated","title":"Entered at 09:47, not 09:20","deviations":["09:47 entry"],"journal":"Late entry."}"""),
            Answer($$"""{"verdict":"{{second}}","title":"Second look","journal":"Read again."}"""));

        var report = await Reviewer(ai).RunForAsync(runId.ToString(), CancellationToken.None);

        var data = JsonNode.Parse(report!.DataJson)!;
        Assert.Equal((verdict, title, second), (data["verdict"]!.GetValue<string>(), report.Title, data["secondReview"]!["verdict"]!.GetValue<string>()));
        Assert.Equal(2, ai.Provider.Requests.Count(r => r.Model == Judge1));
        if (verdict == "unclear") Assert.StartsWith("**Verdict:** unclear: two reviews disagreed.", report.Body);
    }

    [Fact]
    public async Task A_followed_verdict_is_not_asked_twice()
    {
        var ai = BuildOn();
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));
        ai.Provider.On(Judge1, Answer("""{"verdict":"followed","title":"Kept its rules","journal":"Fine."}"""));

        await Reviewer(ai).RunForAsync(runId.ToString(), CancellationToken.None);

        Assert.Single(ai.Provider.Requests, r => r.Model == Judge1);
    }

    [Fact]
    public async Task A_recap_run_is_never_reviewed_whatever_the_case_of_its_marker()
    {
        var ai = BuildOn(tools: [new FakeTool(AiToolNames.Run, _ => new { run = new { strategy = "Ghost" } })]);
        SeedRun(ai, stoppedAt: Ist(15, 31), parameters: """{"session":"Recap","recap_date":"2026-09-30","underlying":"NIFTY"}""");
        SeedRun(ai, stoppedAt: Ist(15, 32), parameters: """{"session":"recap","recap_date":"2026-09-30","underlying":"NIFTY"}""");
        ai.Provider.On(Judge1, Answer("""{"verdict":"followed","title":"Kept its rules","journal":"Fine."}"""));

        await Reviewer(ai, new FixedTime(Ist(15, 46))).RunOnceAsync(Ist(15, 46), CancellationToken.None);

        Assert.Empty(await ai.Db.AiReports.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task A_review_that_throws_on_the_desk_s_side_is_a_failed_try_and_the_next_run_is_not_held_up()
    {
        long broken = 0;
        var ai = BuildOn(tools: [new FakeTool(AiToolNames.Run, args => args.Long("runId") == broken
            ? throw new InvalidOperationException("Sequence contains more than one element")
            : new { run = new { strategy = "Ghost" } })]);
        broken = SeedRun(ai, stoppedAt: Ist(15, 31));
        long next = SeedRun(ai, stoppedAt: Ist(15, 32));
        ai.Provider.On(Judge1, Answer("""{"verdict":"followed","title":"Kept its rules","journal":"Fine."}"""));
        var reviewer = Reviewer(ai, new FixedTime(Ist(15, 46)));

        // Its get_run fails: recorded as a failed try, so the 15-minute retry and the three-try limit apply to it.
        Assert.True(await reviewer.RunOnceAsync(Ist(15, 46), CancellationToken.None));
        var failed = await ai.Db.AiReports.AsNoTracking().SingleAsync();
        Assert.Equal((broken.ToString(), AiReportStatus.Failed, 1), (failed.SubjectId, failed.Status, failed.Attempts));
        Assert.Contains("Sequence contains more than one element", failed.Error);
        Assert.Equal(IstTime.DateOf(Ist(9, 15)), failed.SessionDate);

        // A minute later the next run is reviewed, not the same one thrown on again.
        Assert.True(await reviewer.RunOnceAsync(Ist(15, 47), CancellationToken.None));
        Assert.Equal(AiReportStatus.Ok, (await ai.Db.AiReports.AsNoTracking().SingleAsync(r => r.SubjectId == next.ToString())).Status);
    }

    // ---------- the news analyst ----------

    [Fact]
    public async Task The_news_batch_takes_recent_unread_items_filings_first_and_never_the_backfill()
    {
        var ai = BuildOn();
        var now = DateTime.UtcNow;
        ai.Db.NewsItems.AddRange(
            News(1, "RBI holds the repo rate at 6.5%", now.AddHours(-2)),
            News(2, "Old 2020 headline", new DateTime(2020, 3, 1, 5, 0, 0, DateTimeKind.Utc), firstSeen: now.AddHours(-1)));
        ai.Db.CorporateAnnouncements.Add(new CorporateAnnouncement
        {
            Id = 7, Symbol = "TCS", Company = "TCS", Subject = "Order win", Details = "An order worth Rs 1,200 crore.",
            AnnouncedUtc = now.AddHours(-1), FirstSeenUtc = now.AddHours(-1), UniqueKey = "k7",
        });
        await ai.Db.SaveChangesAsync();

        var batch = await News(ai).NextBatchAsync(now, CancellationToken.None);

        Assert.Equal(new[] { "f7", "n1" }, batch.Select(i => i.Id));
    }

    [Fact]
    public async Task Each_extracted_record_is_checked_against_its_source_and_stored()
    {
        var ai = BuildOn();
        var now = DateTime.UtcNow;
        ai.Db.NewsItems.AddRange(
            News(1, "Infosys Q2 net profit rises 8% to Rs 6,506 crore", now.AddHours(-1)),
            News(2, "Sensex ends flat", now.AddHours(-1)),
            News(3, "Crude falls 2%", now.AddHours(-1)));
        await ai.Db.SaveChangesAsync();
        ai.Provider.On(Extract1, Answer("""
            {"items":[
              {"id":"n1","event":"results","direction":"positive","symbols":["infy"],"confidence":0.9,"summary":"Infosys profit up 8%",
               "numbers":[{"what":"net profit","value":6506,"unit":"crore","quote":"Rs 6,506 crore"}]},
              {"id":"n2","event":"none","direction":"neutral","symbols":[],"confidence":0.8,"summary":"Flat close",
               "numbers":[{"what":"change","value":0.4,"unit":"%","quote":"up 0.4%"}]}
            ]}
            """));

        Assert.True(await News(ai).RunOnceAsync(now, CancellationToken.None));

        var reports = await ai.Db.AiReports.OrderBy(r => r.SubjectId).ToListAsync();
        Assert.Equal(new[] { AiReportStatus.Ok, AiReportStatus.Invalid, AiReportStatus.Invalid }, reports.Select(r => r.Status));
        Assert.Equal("INFY", JsonNode.Parse(reports[0].DataJson)!["symbols"]![0]!.GetValue<string>());
        Assert.Contains("\"up 0.4%\" is not in the item's text", reports[1].Error);
        Assert.Equal("The answer left this item out.", reports[2].Error);
    }

    [Fact]
    public async Task A_full_batch_means_a_backlog_so_a_second_batch_is_read_in_the_same_turn()
    {
        var ai = BuildOn();
        var now = DateTime.UtcNow;
        ai.Db.NewsItems.AddRange(Enumerable.Range(1, 10).Select(i => News(i, $"Headline {i}", now.AddMinutes(-i))));
        await ai.Db.SaveChangesAsync();
        ai.Provider.On(Extract1, Answer("""{"items":[]}"""), Answer("""{"items":[]}"""));

        Assert.True(await News(ai).RunOnceAsync(now, CancellationToken.None));

        // Eight in the first batch, the two left in a second: every item has its report.
        Assert.Equal(10, await ai.Db.AiReports.CountAsync());
    }

    [Fact]
    public async Task An_answer_cut_off_at_the_token_limit_keeps_its_whole_records_and_reads_the_rest_again()
    {
        var ai = BuildOn();
        var now = DateTime.UtcNow;
        ai.Db.NewsItems.AddRange(
            News(1, "Infosys Q2 net profit rises 8% to Rs 6,506 crore", now.AddHours(-1)),
            News(2, "Sensex ends flat", now.AddHours(-1)),
            News(3, "Crude falls 2%", now.AddHours(-1)));
        await ai.Db.SaveChangesAsync();
        // Call 122 on 1 Oct, in small: finish "length" in the middle of the second record.
        ai.Provider.On(Extract1, Script.Sse(
            Chunk(reasoning: "Thinking."),
            Chunk(content: """
                {"items":[
                  {"id":"n1","event":"results","direction":"positive","symbols":["INFY"],"confidence":0.9,"summary":"Infosys profit up 8%",
                   "numbers":[{"what":"net profit","value":6506,"unit":"crore","quote":"Rs 6,506 crore"}]},
                  {"id":"n2","event":"none","direction":"neu
                """, finish: "length"),
            """{"choices":[],"usage":{"prompt_tokens":20,"completion_tokens":6000,"total_tokens":6020}}""",
            "[DONE]"));

        Assert.True(await News(ai).RunOnceAsync(now, CancellationToken.None));

        var reports = await ai.Db.AiReports.OrderBy(r => r.SubjectId).ToListAsync();
        Assert.Equal(new[] { AiReportStatus.Ok, AiReportStatus.Failed, AiReportStatus.Failed }, reports.Select(r => r.Status));
        Assert.All(reports.Skip(1), r => Assert.Equal("The answer was cut off at the token limit before this item.", r.Error));
    }

    [Fact]
    public async Task An_answer_with_no_json_at_all_fails_the_batch_to_be_read_again_not_judged_invalid()
    {
        var ai = BuildOn();
        var now = DateTime.UtcNow;
        ai.Db.NewsItems.AddRange(News(1, "Sensex ends flat", now.AddHours(-1)), News(2, "Crude falls 2%", now.AddHours(-1)));
        await ai.Db.SaveChangesAsync();
        // Call 168 on 1 Oct: the model's thinking came back as its answer, and it stopped there.
        ai.Provider.On(Extract1, Answer("Here's a thinking process:\n\n1. Analyze user input: a list of 2 items. I'll set event to \"none\"."));

        Assert.True(await News(ai).RunOnceAsync(now, CancellationToken.None));

        var reports = await ai.Db.AiReports.ToListAsync();
        Assert.All(reports, r => Assert.Equal((AiReportStatus.Failed, "The answer was not the JSON object asked for."), (r.Status, r.Error)));
        Assert.Equal(2, reports.Count);
    }

    [Fact]
    public async Task One_broken_record_is_invalid_on_its_own_and_the_rest_of_the_batch_is_kept()
    {
        var ai = BuildOn();
        var now = DateTime.UtcNow;
        ai.Db.NewsItems.AddRange(
            News(1, "Kotak Mahindra Bank names a new MD and CEO", now.AddHours(-1)),
            News(2, "Sensex ends flat", now.AddHours(-1)),
            News(3, "Crude falls", now.AddHours(-1)));
        await ai.Db.SaveChangesAsync();
        // Call 119 on 1 Oct: one summary without its quotes made the whole answer unreadable.
        ai.Provider.On(Extract1, Answer("""
            {"items":[
              {"id":"n1","event":"management","direction":"positive","symbols":["KOTAKBANK"],"confidence":0.9,"summary": Kotak names a new CEO.},
              {"id":"n2","event":"none","direction":"neutral","symbols":[],"confidence":0.8,"summary":"Flat close"},
              {"id":"n3","event":"macro data","direction":"negative","symbols":[],"confidence":0.7,"summary":"Crude down"}
            ]}
            """));

        Assert.True(await News(ai).RunOnceAsync(now, CancellationToken.None));

        var reports = await ai.Db.AiReports.OrderBy(r => r.SubjectId).ToListAsync();
        Assert.Equal(new[] { AiReportStatus.Invalid, AiReportStatus.Ok, AiReportStatus.Ok }, reports.Select(r => r.Status));
        Assert.Equal("Its record in the answer was not valid JSON.", reports[0].Error);
    }

    [Theory]
    [InlineData("""{"id":"n1","event":"rumour","direction":"positive","confidence":0.5}""", "not one of the listed events")]
    [InlineData("""{"id":"n1","event":"other","direction":"up","confidence":0.5}""", "direction")]
    [InlineData("""{"id":"n1","event":"other","direction":"neutral","confidence":7}""", "confidence")]
    public void A_record_outside_the_asked_lists_is_invalid(string record, string expected)
    {
        var (status, _, _, _, error) = NewsAnalystAgent.Check(JsonNode.Parse(record)!.AsObject(), "Some headline");

        Assert.Equal(AiReportStatus.Invalid, status);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void A_quote_matches_across_case_spacing_and_typographic_quotes()
    {
        var record = JsonNode.Parse("""{"event":"guidance","direction":"positive","confidence":0.6,"numbers":[{"what":"growth","value":12,"unit":"%","quote":"growth of  12%"}]}""")!.AsObject();

        var (status, _, _, _, error) = NewsAnalystAgent.Check(record, "The company expects “Growth of 12%” next year");

        Assert.True(status == AiReportStatus.Ok, error);
    }

    [Fact]
    public async Task The_news_analyst_waits_its_interval_between_batches()
    {
        var ai = BuildOn();
        ai.Db.NewsItems.Add(News(1, "Headline", DateTime.UtcNow.AddHours(-1)));
        await ai.Db.SaveChangesAsync();
        ai.Provider.On(Extract1, Answer("""{"items":[]}"""));
        var state = new AiSchedulerState();
        var news = News(ai, state);
        var now = DateTime.UtcNow;

        Assert.True(await news.RunOnceAsync(now, CancellationToken.None));
        Assert.False(await news.RunOnceAsync(now.AddMinutes(5), CancellationToken.None));
        Assert.Single(ai.Provider.Requests);
    }

    // ---------- the incident explainer ----------

    [Fact]
    public async Task Only_live_incidents_of_medium_or_worse_from_the_last_day_are_explained()
    {
        var ai = BuildOn();
        var now = DateTime.UtcNow;
        ai.Db.Incidents.AddRange(
            Incident(1, IncidentSeverity.Low, IncidentStatus.Open, now.AddHours(-1)),
            Incident(2, IncidentSeverity.High, IncidentStatus.Resolved, now.AddHours(-1)),
            Incident(3, IncidentSeverity.Medium, IncidentStatus.Open, now.AddDays(-3)),
            Incident(4, IncidentSeverity.Critical, IncidentStatus.Acknowledged, now.AddHours(-2)));
        await ai.Db.SaveChangesAsync();

        Assert.Equal(4, await Explainer(ai).NextDueAsync(now, CancellationToken.None));
    }

    [Fact]
    public async Task An_explanation_reads_the_masked_evidence_and_is_stored_in_three_parts()
    {
        var ai = BuildOn();
        ai.Db.Incidents.Add(Incident(9, IncidentSeverity.High, IncidentStatus.Open, DateTime.UtcNow.AddMinutes(-5),
            evidence: """["feed silent 120s","db password=hunter2"]"""));
        await ai.Db.SaveChangesAsync();
        ai.Provider.On(AnalystFirst, Answer("""{"title":"Dhan feed went quiet","what":"No ticks for 2 minutes.","why":"The feed's socket stalled.","do":"Restart the Dhan feed from Data → Feeds.","urgency":"now","confidence":0.7}"""));

        var report = await Explainer(ai).RunForAsync("9", CancellationToken.None);

        Assert.Equal(AiReportStatus.Ok, report!.Status);
        Assert.Contains("**What to do** (now). Restart the Dhan feed", report.Body);
        Assert.DoesNotContain("hunter2", ai.Provider.Requests.Single().Body);
    }

    // ---------- the reports endpoints ----------

    [Fact]
    public async Task Reports_list_by_subject_and_the_news_validity_is_counted_per_agent()
    {
        var ai = BuildOn();
        var day = IstTime.DateOf(DateTime.UtcNow);
        ai.Db.AiReports.AddRange(
            Report(AiCatalog.TradeReviewer, AiReportSubject.Run, "412", AiReportStatus.Ok, day),
            Report(AiCatalog.TradeReviewer, AiReportSubject.Run, "413", AiReportStatus.Ok, day),
            Report(AiCatalog.NewsAnalyst, AiReportSubject.News, "1", AiReportStatus.Ok, day),
            Report(AiCatalog.NewsAnalyst, AiReportSubject.News, "2", AiReportStatus.Ok, day),
            Report(AiCatalog.NewsAnalyst, AiReportSubject.News, "3", AiReportStatus.Ok, day),
            Report(AiCatalog.NewsAnalyst, AiReportSubject.News, "4", AiReportStatus.Invalid, day),
            Report(AiCatalog.NewsAnalyst, AiReportSubject.News, "5", AiReportStatus.Failed, day));
        await ai.Db.SaveChangesAsync();
        var controller = ai.Controller();

        var one = Body<AlgoTrading.Api.Controllers.AiReportPage>(await controller.Reports(agent: AiCatalog.TradeReviewer, subjectId: "412"));
        var stats = Body<AlgoTrading.Api.Controllers.AiReportStats>(await controller.ReportStats(7, CancellationToken.None));

        var review = Assert.Single(one.Reports);
        Assert.Equal("/trade/runs/412", review.Link);
        var news = stats.Agents.Single(a => a.AgentKey == AiCatalog.NewsAnalyst);
        Assert.Equal((5, 3, 1, 1), (news.Total, news.Ok, news.Invalid, news.Failed));
        Assert.Equal(75.0, news.ValidPercent); // failures are not counted against validity: no answer was checked
    }

    private static AiReport Report(string agent, string subjectType, string subjectId, string status, DateOnly day) => new()
    {
        AgentKey = agent, SubjectType = subjectType, SubjectId = subjectId, Status = status, SessionDate = day,
        CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow, Title = $"{subjectType} {subjectId}", Attempts = 1,
    };

    private static T Body<T>(Microsoft.AspNetCore.Mvc.IActionResult result) =>
        Assert.IsType<T>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result).Value);

    // ---------- the scheduler ----------

    [Fact]
    public async Task The_scheduler_runs_each_switched_on_agent_and_survives_one_that_throws()
    {
        var ai = BuildOn();
        await ai.Store.SetAgentEnabledAsync(AiCatalog.IncidentExplainer, false, "upendra", null);
        var throws = new StubAgent(AiCatalog.TradeReviewer, fail: true);
        var off = new StubAgent(AiCatalog.IncidentExplainer);
        var runs = new StubAgent(AiCatalog.NewsAnalyst);

        await Scheduler(ai, throws, off, runs).RunTickAsync(CancellationToken.None);

        Assert.Equal(1, throws.Calls);
        Assert.Equal(0, off.Calls);
        Assert.Equal(1, runs.Calls);
    }

    [Fact]
    public async Task Each_agent_runs_in_a_scope_of_its_own_so_one_failed_save_cannot_spoil_the_next()
    {
        var ai = BuildOn();
        var seen = new List<(string Key, object Scope)>();
        var services = new ServiceCollection();
        services.AddScoped(_ => ai.Store);
        services.AddScoped<ScopeToken>();
        foreach (var key in new[] { AiCatalog.TradeReviewer, AiCatalog.NewsAnalyst })
        {
            services.AddScoped<IAiScheduledAgent>(sp => new ScopeProbe(key, sp.GetRequiredService<ScopeToken>(), seen));
        }

        await new AiAgentScheduler(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), ai.Options,
            NullLogger<AiAgentScheduler>.Instance).RunTickAsync(CancellationToken.None);

        Assert.Equal(new[] { AiCatalog.TradeReviewer, AiCatalog.NewsAnalyst }, seen.Select(x => x.Key));
        Assert.NotSame(seen[0].Scope, seen[1].Scope);
    }

    private sealed class ScopeToken;

    private sealed class ScopeProbe(string key, ScopeToken scope, List<(string, object)> seen) : IAiScheduledAgent
    {
        public string AgentKey => key;

        public Task<bool> RunOnceAsync(DateTime nowUtc, CancellationToken cancellationToken)
        {
            seen.Add((key, scope));
            return Task.FromResult(true);
        }

        public Task<AiReport?> RunForAsync(string? subjectId, CancellationToken cancellationToken) => Task.FromResult<AiReport?>(null);
    }

    [Fact]
    public async Task Without_a_key_or_with_the_scheduler_off_no_agent_runs()
    {
        var noKey = Build(Settings(s => s.ApiKey = ""));
        var off = Build(Settings(s => s.SchedulerEnabled = false));
        var a = new StubAgent(AiCatalog.NewsAnalyst);
        var b = new StubAgent(AiCatalog.NewsAnalyst);

        await Scheduler(noKey, a).RunTickAsync(CancellationToken.None);
        await Scheduler(off, b).RunTickAsync(CancellationToken.None);

        Assert.Equal(0, a.Calls + b.Calls);
    }

    // ---------- helpers ----------

    /// <summary>The kit with the three scheduled agents switched on, as the owner would.</summary>
    [Fact]
    public async Task A_review_is_given_the_market_on_the_runs_own_day_not_the_day_it_is_written()
    {
        // 1 Oct: catching up on 29 Sep, the reviewer took 1 Oct's BANKNIFTY for 29 Sep's close.
        var ai = BuildOn(tools: [new FakeTool(AiToolNames.Run, _ => new { runId = 1 }), new FakeTool(AiToolNames.StrategySpec, _ => new { name = "Ghost" })]);
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));
        void Bar(DateTime at, decimal o, decimal h, decimal l, decimal c) => ai.Db.LiveBars.Add(new LiveBar
        {
            Symbol = "NSE:NIFTY50-INDEX", Resolution = "1m", BarStartUtc = at, Open = o, High = h, Low = l, Close = c,
        });
        Bar(Ist(9, 15), 54600m, 54650m, 54580m, 54620m);
        Bar(Ist(12, 0), 54400m, 54700m, 54350m, 54500m);
        Bar(Ist(15, 29), 54300m, 54320m, 54250m, 54259.95m);
        Bar(Ist(10, 0).AddDays(1), 1m, 99999m, 1m, 1m);   // the next day: not the run's
        await ai.Db.SaveChangesAsync();
        ai.Provider.On(Judge1, Answer("""{"verdict":"followed","title":"t","followed":[],"deviations":[],"staleFills":0,"marketContext":"","lesson":"","journal":"j"}"""));

        await Reviewer(ai).RunForAsync(runId.ToString(), CancellationToken.None);

        var messages = JsonNode.Parse(ai.Provider.Requests.Single().Body)!["messages"]!.AsArray();
        string system = messages[0]!["content"]!.GetValue<string>();
        string question = messages[1]!["content"]!.GetValue<string>();
        Assert.Contains("open 54600 (09:15), high 54700 (12:00), low 54250 (15:29), last 54259.95 (15:29 bar), 3 minute bars", question);
        Assert.Contains("At the run's stop (15:31): 54259.95", question);
        Assert.Contains("answer for now, not for this day", question);
        Assert.Contains("never judge a fill against them", system);
    }

    [Fact]
    public async Task An_MCX_run_in_the_US_winter_is_given_its_session_to_the_23_55_close()
    {
        // Monday 2 Nov 2026: New York is back on standard time and MCX trades to 23:55 IST.
        static DateTime At(int hour, int minute) => IstTime.FromIst(new DateTime(2026, 11, 2, hour, minute, 0));
        const string crude = "MCX:CRUDEOIL26NOVFUT";
        var ai = BuildOn();
        long runId = SeedRun(ai, stoppedAt: At(23, 55), strategy: "CrudeBreakout", started: At(9, 0), symbol: crude);
        void Bar(DateTime at, decimal o, decimal h, decimal l, decimal c) => ai.Db.LiveBars.Add(new LiveBar
        {
            Symbol = crude, Resolution = "1m", BarStartUtc = at, Open = o, High = h, Low = l, Close = c,
        });
        Bar(At(9, 0), 5600m, 5610m, 5590m, 5605m);
        Bar(At(23, 29), 5640m, 5655m, 5635m, 5650m);
        Bar(At(23, 54), 5660m, 5700m, 5655m, 5698m);
        await ai.Db.SaveChangesAsync();
        var run = await ai.Db.SimulationRuns.SingleAsync(r => r.Id == runId);

        string market = await Reviewer(ai).MarketOnDayAsync(run, new DateOnly(2026, 11, 2), CancellationToken.None);

        Assert.Contains("high 5700 (23:54), low 5590 (09:00), last 5698 (23:54 bar), 3 minute bars", market);
        Assert.Contains("At the run's stop (23:55): 5698.", market);
    }

    [Fact]
    public async Task Without_recorded_bars_the_reviewer_is_told_the_days_prices_are_not_known()
    {
        var ai = BuildOn();
        long runId = SeedRun(ai, stoppedAt: Ist(15, 31));
        var run = await ai.Db.SimulationRuns.SingleAsync(r => r.Id == runId);

        string market = await Reviewer(ai).MarketOnDayAsync(run, IstTime.DateOf(Ist(9, 15)), CancellationToken.None);

        Assert.Contains("no minute bars were recorded for 2026-09-30", market);
        Assert.Contains("Do not take them from get_quotes", market);
    }

    internal static Services BuildOn(AiSettings? settings = null, params IAiTool[] tools)
    {
        var ai = Build(settings, null, tools);
        foreach (var key in new[] { AiCatalog.TradeReviewer, AiCatalog.NewsAnalyst, AiCatalog.IncidentExplainer })
        {
            ai.Store.SetAgentEnabledAsync(key, true, "upendra", null).GetAwaiter().GetResult();
        }

        return ai;
    }

    private const string AnalystFirst = "moonshotai/kimi-k3";

    internal static long SeedRun(Services ai, DateTime? stoppedAt, string strategy = "Ghost", string parameters = """{"underlying":"NIFTY"}""",
        string status = "Stopped", DateTime? started = null, string symbol = "NSE:NIFTY50-INDEX")
    {
        var run = new SimulationRun
        {
            UserId = 1, Mode = "LivePaper", Status = status, StrategyName = strategy, Symbol = symbol,
            ParametersJson = parameters, CreatedUtc = started ?? Ist(9, 15), StartedUtc = started ?? Ist(9, 15), CompletedUtc = stoppedAt,
        };
        ai.Db.SimulationRuns.Add(run);
        ai.Db.SaveChanges();
        return run.Id;
    }

    private static NewsItem News(long id, string title, DateTime published, DateTime? firstSeen = null) => new()
    {
        Id = id, Source = "test", Category = "markets", Title = title, Summary = string.Empty, Link = $"https://example.com/{id}",
        LinkHash = $"h{id}", PublishedUtc = published, FirstSeenUtc = firstSeen ?? published,
    };

    private static Incident Incident(long id, string severity, string status, DateTime firstSeen, string? evidence = null) => new()
    {
        Id = id, Fingerprint = $"f{id}", Agent = "trading", Rule = "feed_silent", Severity = severity, Status = status,
        Title = $"Incident {id}", Summary = "Feed quiet", EvidenceJson = evidence, FirstSeenUtc = firstSeen, LastSeenUtc = firstSeen,
    };

    internal static TradeReviewerAgent Reviewer(Services ai, TimeProvider? reportClock = null) => new(
        ai.Db, ai.Gateway, new AiReportWriter(ai.Db, ai.Options, reportClock), ai.Toolbox, new AiSchedulerState(),
        new MarketSessionService(new WeekendsOnly()), ai.Options, NullLogger<TradeReviewerAgent>.Instance);

    /// <summary>An exchange calendar with weekends closed and no holidays.</summary>
    internal sealed class WeekendsOnly : IMarketCalendar
    {
        public bool IsLoaded => true;

        public MarketHoliday? HolidayOn(string exchange, DateOnly date) => null;

        public MarketSpecialSession? SpecialSessionOn(string exchange, DateOnly date) => null;

        public bool HasYear(string exchange, int year) => true;

        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    internal sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }

    /// <summary>A clock the test moves.</summary>
    private sealed class Clock(DateTime utc) : TimeProvider
    {
        public DateTime Now { get; set; } = utc;

        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(Now, DateTimeKind.Utc));
    }

    private static NewsAnalystAgent News(Services ai, AiSchedulerState? state = null) => new(
        ai.Db, ai.Gateway, new AiReportWriter(ai.Db, ai.Options), state ?? new AiSchedulerState(), ai.Options, NullLogger<NewsAnalystAgent>.Instance);

    private static IncidentExplainerAgent Explainer(Services ai) => new(
        ai.Db, ai.Gateway, new AiReportWriter(ai.Db, ai.Options), new AiSchedulerState(), NullLogger<IncidentExplainerAgent>.Instance);

    private static AiAgentScheduler Scheduler(Services ai, params IAiScheduledAgent[] agents)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => ai.Store);
        foreach (var agent in agents) services.AddScoped(_ => agent);
        return new AiAgentScheduler(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), ai.Options,
            NullLogger<AiAgentScheduler>.Instance);
    }

    private sealed class StubAgent(string key, bool fail = false) : IAiScheduledAgent
    {
        public int Calls { get; private set; }

        public string AgentKey => key;

        public Task<bool> RunOnceAsync(DateTime nowUtc, CancellationToken cancellationToken)
        {
            Calls++;
            return fail ? throw new InvalidOperationException("boom") : Task.FromResult(true);
        }

        public Task<AiReport?> RunForAsync(string? subjectId, CancellationToken cancellationToken) => Task.FromResult<AiReport?>(null);
    }
}
