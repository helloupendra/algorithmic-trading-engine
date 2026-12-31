using AlgoTrading.Api.Controllers;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Ai;
using Microsoft.AspNetCore.Mvc;
using Xunit;
using static AlgoTrading.UnitTests.AiTestKit;

namespace AlgoTrading.UnitTests;

/// <summary>What the AI costs, in rupees: per call, per agent and day, and never a paid call shown as free.</summary>
public class AiCostsTests
{
    private static readonly AiSettings Defaults = new();

    [Theory]
    [InlineData("claude-code:claude-opus-5-5", AiCosts.Subscription, 0.0)]
    [InlineData("nvidia/nemotron-3.5-embed-1b", AiCosts.Free, 0.0)]
    [InlineData(AiCatalog.LocalEmbeddingModel, AiCosts.Free, 0.0)]
    [InlineData("", AiCosts.None, 0.0)]
    [InlineData(null, AiCosts.None, 0.0)]
    // 1,000,000 in at $4 and 100,000 out at $20 a million.
    [InlineData("bedrock:anthropic.claude-opus-5-5", AiCosts.Metered, 6.0)]
    [InlineData("bedrock:us.anthropic.claude-opus-5-5", AiCosts.Metered, 6.0)]
    [InlineData("bedrock-oss:deepseek.v3.2", AiCosts.Metered, 0.805)]
    public void A_call_costs_what_its_provider_bills(string? model, string basis, double usd)
    {
        var cost = AiCosts.Of(model, 1_000_000, 100_000, Defaults);

        Assert.Equal(basis, cost.Basis);
        Assert.Equal((decimal)usd, cost.Usd);
    }

    [Theory]
    [InlineData("bedrock-oss:qwen.qwen3-235b-a22b-2507")]
    [InlineData("polly:Kajal/neural")]
    public void A_paid_model_with_no_known_price_is_said_to_be_unpriced(string model)
    {
        Assert.Equal(new AiCost(AiCosts.Unpriced, null), AiCosts.Of(model, 1000, 1000, Defaults));
    }

    [Fact]
    public async Task On_the_subscription_every_agent_and_every_day_is_zero_rupees()
    {
        var ai = Build();
        var now = DateTime.UtcNow;
        ai.Db.AiCalls.AddRange(
            Call("news-analyst", "claude-code:claude-haiku-5-5", now, 900, 100),
            Call("news-analyst", "claude-code:claude-haiku-5-5", now.AddDays(-1), 1800, 200),
            Call(AiCatalog.DeskAssistant, "claude-code:claude-opus-5-5", now, 90, 10),
            Call(AiCatalog.DeskAssistant, "claude-code:claude-opus-5-5", now.AddDays(-40), 5, 5));
        await ai.Db.SaveChangesAsync();

        var costs = Assert.IsType<AiCostsDto>(Assert.IsType<OkObjectResult>(await ai.Controller().Costs(7, CancellationToken.None)).Value);

        Assert.Equal(7, costs.Days.Count);
        Assert.All(costs.Days, d => Assert.Equal(0m, d.Rupees));
        Assert.Equal((2, 1100L, 2), (costs.Days[0].Calls, costs.Days[0].Tokens, costs.Days[0].Subscription));
        Assert.Equal((1, 2000L), (costs.Days[1].Calls, costs.Days[1].Tokens));
        Assert.Equal(new[] { "news-analyst", AiCatalog.DeskAssistant }, costs.Agents.Select(a => a.Key));
        Assert.All(costs.Agents, a => Assert.Equal(7, a.Days.Count));
        Assert.Null(costs.RupeesPerDollar);
    }

    [Fact]
    public async Task A_billed_call_is_rupees_at_the_latest_recorded_dollar_and_unknown_without_one()
    {
        var ai = Build();
        ai.Db.AiCalls.Add(Call("ai-trader", "bedrock:anthropic.claude-sonnet-5-5", DateTime.UtcNow, 100_000, 10_000));   // $0.30
        await ai.Db.SaveChangesAsync();
        var controller = ai.Controller();

        async Task<AiCostsDto> Costs() => Assert.IsType<AiCostsDto>(Assert.IsType<OkObjectResult>(await controller.Costs(1, CancellationToken.None)).Value);
        async Task<AiCallSummary> Row() => Assert.IsType<AiCallPage>(Assert.IsType<OkObjectResult>(await controller.Calls()).Value).Calls[0];

        Assert.Null((await Costs()).Days[0].Rupees);
        Assert.Null((await Row()).CostRupees);

        ai.Db.MarketGlobalDaily.AddRange(
            new MarketGlobalDaily { Symbol = "USDINR", Date = new DateOnly(2026, 12, 29), Close = 80m },
            new MarketGlobalDaily { Symbol = "USDINR", Date = new DateOnly(2026, 12, 30), Close = 90m });
        await ai.Db.SaveChangesAsync();

        var costs = await Costs();
        Assert.Equal((27.00m, 1), (costs.Days[0].Rupees, costs.Days[0].Metered));
        Assert.Equal(27.00m, costs.Agents.Single().Days[0].Rupees);
        Assert.Equal((90m, new DateOnly(2026, 12, 30)), (costs.RupeesPerDollar, costs.RateDate));
        Assert.Equal((AiCosts.Metered, 27.00m), ((await Row()).CostBasis, (await Row()).CostRupees));
    }

    private static AiCall Call(string agent, string model, DateTime at, int prompt, int completion) => new()
    {
        AgentKey = agent, Model = model, CreatedUtc = at, CompletedUtc = at, Outcome = AiCallOutcome.Ok,
        PromptTokens = prompt, CompletionTokens = completion, TotalTokens = prompt + completion,
    };
}
