using AlgoTrading.Domain.Constants;
using AlgoTrading.Infrastructure.Ai;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The owner's names for the trend family, as the desk's AI and Ira's data gateway read them. On 12 Dec 2026 the owner
/// asked Ira what "opener" did today; the desk answered that no strategy named opener was running.
/// </summary>
public sealed class StrategyNamesTests
{
    [Theory]
    [InlineData("opener", "TrendRider")]
    [InlineData("Opener", "TrendRider")]
    [InlineData(" BREAKER ", "TrendRiderV2")]
    [InlineData("guard", "TrendRiderV2BE")]
    [InlineData("Sniper", "TrendRiderV2OB")]
    [InlineData("trendrider", "TrendRider")]
    [InlineData("TrendRiderV2OB", "TrendRiderV2OB")]
    [InlineData("spark itm", "SparkITM")]
    [InlineData("SparkITM", "SparkITM")]
    [InlineData("Spark", null)]
    [InlineData("open", null)]
    [InlineData("", null)]
    public void A_name_or_id_of_the_trend_family_reads_as_its_one_id(string text, string? id) =>
        Assert.Equal(id, StrategyNames.IdFor(text));

    [Theory]
    [InlineData("TrendRider", "opener", true)]
    [InlineData("TrendRiderV2", "opener", false)]
    [InlineData("TrendRider", "TrendRider", true)]
    [InlineData("TrendRiderV2", "TrendRider", false)]  // the id alone, not every TrendRider
    [InlineData("TrendRiderV2OB", "TrendRider", false)]
    [InlineData("TrendRiderV2OB", "sniper", true)]
    [InlineData("TrendRiderV2OB", "snip", true)]       // part of the owner's name
    [InlineData("TrendRiderV2BE", "v2", true)]         // part of an id, as before
    [InlineData("GhostTangentCrossingsV2", "ghost", true)]
    [InlineData("Spark", "spark", true)]
    [InlineData("Spark", "ghost", false)]
    [InlineData("SparkITM", "Spark ITM", true)]
    [InlineData("Spark", "Spark ITM", false)]
    [InlineData("Spark", null, true)]                  // no filter: every strategy
    [InlineData("Spark", " ", true)]
    public void A_filter_picks_the_strategy_it_names(string strategyId, string? filter, bool matches) =>
        Assert.Equal(matches, StrategyNames.Matches(strategyId, filter));

    [Fact]
    public void The_rule_the_AI_reads_names_every_pair_of_the_map()
    {
        Assert.Equal(5, StrategyNames.All.Count());
        foreach (var (id, name) in StrategyNames.All)
            Assert.Contains($"{name} is {id}", StrategyNames.OwnerNamesRule.Replace(" and ", ", "), StringComparison.Ordinal);
    }

    [Fact]
    public void The_desk_assistant_and_every_agent_chat_read_the_owners_names()
    {
        var desk = AiCatalog.Agents.Single(a => a.Key == AiCatalog.DeskAssistant);
        Assert.Contains(StrategyNames.OwnerNamesRule, desk.SystemPrompt, StringComparison.Ordinal);

        var chats = AiCatalog.Agents.Where(a => a.Key != AiCatalog.DeskAssistant && a.ChatPrompt.Length > 0).ToList();
        Assert.NotEmpty(chats);
        Assert.All(chats, a => Assert.Contains(StrategyNames.OwnerNamesRule, a.ChatPrompt, StringComparison.Ordinal));
    }
}
