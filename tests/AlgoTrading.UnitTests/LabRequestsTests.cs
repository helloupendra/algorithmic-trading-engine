using System.Text.Json;
using AlgoTrading.Api.Services.Lab;
using AlgoTrading.Contracts.Lab;

namespace AlgoTrading.UnitTests;

/// <summary>
/// What a Strategy Lab request must carry before anything is stored, checked by Python or started.
/// </summary>
public class LabRequestsTests
{
    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static readonly JsonElement Spec = Json("""{"version":1,"name":"Spark","underlying":"NIFTY"}""");

    // ------------------------------------------------------------------
    // Strategies
    // ------------------------------------------------------------------

    [Fact]
    public void A_strategy_with_a_name_and_words_or_a_spec_is_accepted_trimmed()
    {
        Assert.Null(LabRequests.ValidateStrategy(new SaveLabStrategyRequest { Name = "  Spark  ", Text = "buy the break" }, out var words));
        Assert.Equal(new LabRequests.StrategyInput("Spark", "buy the break", null), words);

        Assert.Null(LabRequests.ValidateStrategy(new SaveLabStrategyRequest { Name = "Spark", Spec = Spec }, out var spec));
        Assert.Equal(Spec.GetRawText(), spec!.SpecJson);
        Assert.Equal(string.Empty, spec.Text);
    }

    [Theory]
    [InlineData(null, "words", "name is required.")]
    [InlineData("   ", "words", "name is required.")]
    [InlineData("Spark", null, "A strategy needs its words (text), its spec, or both.")]
    [InlineData("Spark", "   ", "A strategy needs its words (text), its spec, or both.")]
    public void A_strategy_needs_a_name_and_something_to_run(string? name, string? text, string expected)
    {
        Assert.Equal(expected, LabRequests.ValidateStrategy(new SaveLabStrategyRequest { Name = name, Text = text }, out var input));
        Assert.Null(input);
    }

    [Fact]
    public void A_strategy_is_refused_when_too_long_or_its_spec_is_not_an_object()
    {
        Assert.Equal("A request body is required.", LabRequests.ValidateStrategy(null, out _));
        Assert.Equal("name is at most 120 characters.",
            LabRequests.ValidateStrategy(new SaveLabStrategyRequest { Name = new string('x', 121), Text = "t" }, out _));
        Assert.StartsWith("text is at most",
            LabRequests.ValidateStrategy(new SaveLabStrategyRequest { Name = "n", Text = new string('x', LabRequests.MaxTextLength + 1) }, out _));
        Assert.Equal("spec must be one JSON object.",
            LabRequests.ValidateStrategy(new SaveLabStrategyRequest { Name = "n", Spec = Json("[1, 2]") }, out _));
        Assert.StartsWith("spec is at most",
            LabRequests.ValidateStrategy(new SaveLabStrategyRequest { Name = "n", Spec = Json($$"""{"x":"{{new string('a', LabRequests.MaxSpecLength)}}"}""") }, out _));
    }

    [Fact]
    public void A_null_spec_is_no_spec()
    {
        Assert.Null(LabRequests.ValidateStrategy(new SaveLabStrategyRequest { Name = "n", Text = "t", Spec = Json("null") }, out var input));
        Assert.Null(input!.SpecJson);
    }

    // ------------------------------------------------------------------
    // Parse and check
    // ------------------------------------------------------------------

    [Fact]
    public void Parse_needs_words_and_check_needs_a_spec_object()
    {
        Assert.NotNull(LabRequests.ValidateParse(null, out _));
        Assert.NotNull(LabRequests.ValidateParse(new LabParseRequest { Text = "  " }, out _));
        Assert.Null(LabRequests.ValidateParse(new LabParseRequest { Text = " candle 1 is 09:20 " }, out var text));
        Assert.Equal("candle 1 is 09:20", text);

        Assert.Equal("spec is required.", LabRequests.ValidateCheck(new LabCheckRequest(), out _));
        Assert.Equal("spec must be one JSON object.", LabRequests.ValidateCheck(new LabCheckRequest { Spec = Json("\"NIFTY\"") }, out _));
        Assert.Null(LabRequests.ValidateCheck(new LabCheckRequest { Spec = Spec }, out var spec));
        Assert.Equal(Spec.GetRawText(), spec.GetRawText());
    }

    // ------------------------------------------------------------------
    // Runs
    // ------------------------------------------------------------------

    [Fact]
    public void A_run_takes_a_spec_and_an_ist_period()
    {
        var request = new StartLabRunRequest { StrategyId = 3, Name = " ", Spec = Spec, From = "2025-12-04", To = "2026-11-27" };

        Assert.Null(LabRequests.ValidateRun(request, out var input));
        Assert.Null(input!.Name);                                       // blank: the spec's name is used
        Assert.Equal(new DateOnly(2025, 12, 4), input.From);
        Assert.Equal(new DateOnly(2026, 11, 27), input.To);
    }

    [Theory]
    [InlineData(null, "2026-01-01", "from is required (yyyy-MM-dd).")]
    [InlineData("04-12-2025", "2026-01-01", "from is required (yyyy-MM-dd).")]
    [InlineData("2025-12-04", "", "to is required (yyyy-MM-dd).")]
    [InlineData("2026-01-02", "2026-01-01", "to must be on or after from.")]
    public void A_run_period_must_be_two_dates_in_order(string? from, string? to, string expected)
    {
        var request = new StartLabRunRequest { Spec = Spec, From = from, To = to };
        Assert.Equal(expected, LabRequests.ValidateRun(request, out var input));
        Assert.Null(input);
    }

    [Fact]
    public void A_run_on_a_single_day_is_a_period()
        => Assert.Null(LabRequests.ValidateRun(new StartLabRunRequest { Spec = Spec, From = "2026-11-27", To = "2026-11-27" }, out _));

    [Fact]
    public void A_run_needs_a_spec_object_and_a_real_strategy_id()
    {
        Assert.Equal("spec is required.", LabRequests.ValidateRun(new StartLabRunRequest { From = "2026-01-01", To = "2026-01-02" }, out _));
        Assert.Equal("spec must be one JSON object.",
            LabRequests.ValidateRun(new StartLabRunRequest { Spec = Json("1"), From = "2026-01-01", To = "2026-01-02" }, out _));
        Assert.StartsWith("strategyId",
            LabRequests.ValidateRun(new StartLabRunRequest { StrategyId = 0, Spec = Spec, From = "2026-01-01", To = "2026-01-02" }, out _));
        Assert.Equal("name is at most 120 characters.",
            LabRequests.ValidateRun(new StartLabRunRequest { Name = new string('n', 121), Spec = Spec, From = "2026-01-01", To = "2026-01-02" }, out _));
    }

    [Fact]
    public void A_period_must_lie_where_both_the_index_and_the_options_have_bars()
    {
        var coverage = new LabCoverageResponse
        {
            Underlying = "NIFTY",
            IndexFrom = new DateOnly(2020, 1, 1), IndexTo = new DateOnly(2026, 12, 4),
            OptionsFrom = new DateOnly(2021, 6, 1), OptionsTo = new DateOnly(2026, 11, 27),
        };

        Assert.Null(LabRequests.ValidatePeriod(new DateOnly(2021, 6, 1), new DateOnly(2026, 11, 27), coverage));
        Assert.Equal("NIFTY data starts on 2021-06-01; from 2021-05-31 is before it.",
            LabRequests.ValidatePeriod(new DateOnly(2021, 5, 31), new DateOnly(2026, 1, 1), coverage));
        Assert.Equal("NIFTY data ends on 2026-11-27; to 2026-12-01 is after it.",
            LabRequests.ValidatePeriod(new DateOnly(2025, 1, 1), new DateOnly(2026, 12, 1), coverage));
    }

    [Fact]
    public void An_unknown_coverage_bounds_nothing()
    {
        Assert.Null(LabRequests.ValidatePeriod(new DateOnly(2001, 1, 1), new DateOnly(2030, 1, 1), null));
        Assert.Null(LabRequests.ValidatePeriod(new DateOnly(2001, 1, 1), new DateOnly(2030, 1, 1), new LabCoverageResponse { Underlying = "SENSEX" }));

        // Only the options known: they alone bound the period.
        var optionsOnly = new LabCoverageResponse { Underlying = "SENSEX", OptionsFrom = new DateOnly(2024, 1, 1), OptionsTo = new DateOnly(2026, 1, 1) };
        Assert.NotNull(LabRequests.ValidatePeriod(new DateOnly(2023, 12, 31), new DateOnly(2025, 1, 1), optionsOnly));
        Assert.Null(LabRequests.ValidatePeriod(new DateOnly(2024, 1, 1), new DateOnly(2026, 1, 1), optionsOnly));
    }

    // ------------------------------------------------------------------
    // The runner's reports
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("37", 37)]
    [InlineData("37.5", 38)]
    [InlineData("-4", 0)]
    [InlineData("140", 100)]
    public void Progress_is_clamped_to_0_100_and_rounded(string given, int expected)
    {
        Assert.Null(LabRequests.ValidateProgress(new LabProgressRequest { Progress = decimal.Parse(given, System.Globalization.CultureInfo.InvariantCulture), Message = "  month 3 of 12  " }, out var progress, out var message));
        Assert.Equal(expected, progress);
        Assert.Equal("month 3 of 12", message);
    }

    [Fact]
    public void Progress_needs_a_number_and_complete_needs_a_report_object()
    {
        Assert.NotNull(LabRequests.ValidateProgress(new LabProgressRequest { Message = "x" }, out _, out _));
        Assert.NotNull(LabRequests.ValidateProgress(null, out _, out _));

        Assert.NotNull(LabRequests.ValidateComplete(null, out _));
        Assert.NotNull(LabRequests.ValidateComplete(new LabCompleteRequest { Result = Json("[]") }, out _));
        Assert.Null(LabRequests.ValidateComplete(new LabCompleteRequest { Result = Json("""{"summary":{"net":1}}""") }, out var json));
        Assert.Equal("""{"summary":{"net":1}}""", json);
    }

    [Fact]
    public void A_failure_without_a_reason_is_still_recorded()
    {
        Assert.Equal("The runner reported a failure without a reason.", LabRequests.ValidateFail(new LabFailRequest { Error = " " }));
        Assert.Equal("no option bars for 2021", LabRequests.ValidateFail(new LabFailRequest { Error = " no option bars for 2021 " }));
        Assert.Equal(4000, LabRequests.ValidateFail(new LabFailRequest { Error = new string('e', 5000) }).Length);
    }
}
