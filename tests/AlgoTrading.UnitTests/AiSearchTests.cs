using System.Text.Json.Nodes;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Services.AiSearch;
using AlgoTrading.Api.Services.AiTools;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Ai;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static AlgoTrading.UnitTests.AiTestKit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The Assistant's search over the desk's docs: how a doc is cut into
/// passages, how the index keeps in step with the files, and what a search
/// returns.
/// </summary>
public sealed class AiSearchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ai-docs-").FullName;
    private readonly string _dbName = Guid.NewGuid().ToString("N");

    /// <summary>The kit on a named in-memory database, so each DI scope can open its own context on it.</summary>
    private Services Kit(AiSettings? settings = null) => Build(settings, NewDb(_dbName));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---------- cutting a doc ----------

    [Fact]
    public void A_doc_is_cut_at_its_sections_each_passage_carrying_its_heading_trail()
    {
        var passages = AiDocChunker.Chunk("modules/risk.md", """
            # Risk
            The guard.
            ## Overall stop
            Measured per day, net of charges.
            ### Scope
            A run can ask for the whole replay.
            ## Kill switch
            Stops every run.
            """);

        Assert.Equal(new[] { "Risk", "Risk › Overall stop", "Risk › Overall stop › Scope", "Risk › Kill switch" }, passages.Select(p => p.Heading));
        Assert.Equal("Measured per day, net of charges.", passages[1].Text);
        Assert.Equal(new[] { 0, 1, 2, 3 }, passages.Select(p => p.Ordinal));
    }

    [Fact]
    public void Comments_are_left_out_and_a_hash_line_inside_code_is_not_a_heading()
    {
        var passages = AiDocChunker.Chunk("strategies/X.md", """
            # X
            <!-- verification SQL: select * from secrets -->
            Before the code.
            ```bash
            # not a heading
            echo hi
            ```
            After the code.
            """);

        var only = Assert.Single(passages);
        Assert.DoesNotContain("verification SQL", only.Text);
        Assert.Contains("# not a heading", only.Text);
        Assert.Equal("X", only.Heading);
    }

    [Fact]
    public void A_long_section_is_split_under_the_passage_limit_and_hashes_are_stable()
    {
        string paragraph = string.Join(" ", Enumerable.Repeat("The desk records every tick and every order.", 30));
        string doc = "# Long\n" + string.Join("\n\n", Enumerable.Repeat(paragraph, 4));

        var first = AiDocChunker.Chunk("a.md", doc);
        var again = AiDocChunker.Chunk("a.md", doc);

        Assert.True(first.Count > 1);
        Assert.All(first, p => Assert.True(p.Text.Length <= AiDocChunker.MaxChars, $"{p.Text.Length} characters"));
        Assert.Equal(first.Select(p => p.Hash), again.Select(p => p.Hash));
    }

    // ---------- keeping the index in step ----------

    [Fact]
    public async Task Only_new_or_changed_passages_are_embedded_and_a_deleted_doc_s_passages_go()
    {
        var ai = Kit();
        Write("modules/risk.md", "# Risk\nThe overall stop is measured per day.\n## Kill switch\nStops every run.");
        Write("modules/chain.md", "# Chain\nWalls sit on their own side of spot.");
        var indexer = Indexer(ai, out _);

        var first = await indexer.IndexAsync(_root, CancellationToken.None);
        int embedsAfterFirst = ai.Provider.Requests.Count;
        var unchanged = await indexer.IndexAsync(_root, CancellationToken.None);
        Write("modules/risk.md", "# Risk\nThe overall stop is measured per day, net of charges.\n## Kill switch\nStops every run.");
        File.Delete(Path.Combine(_root, "modules", "chain.md"));
        var changed = await indexer.IndexAsync(_root, CancellationToken.None);

        Assert.Equal((3, 0), first);
        Assert.Equal((0, 0), unchanged);
        Assert.Equal(1, embedsAfterFirst);
        Assert.Equal((1, 2), changed);
        Assert.Equal(new[] { "modules/risk.md" }, await ai.Db.AiDocChunks.Select(c => c.Path).Distinct().ToListAsync());
        Assert.Equal("passage", JsonNode.Parse(ai.Provider.Requests[0].Body)!["input_type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Each_indexing_run_that_did_something_is_one_row_on_the_calls_tab()
    {
        var ai = Kit();
        Write("a.md", "# A\nOne passage.");

        await Indexer(ai, out _).IndexAsync(_root, CancellationToken.None);

        var call = await ai.Db.AiCalls.SingleAsync();
        Assert.Equal((AiCatalog.DocIndex, "index", AiCallOutcome.Ok, AiCatalog.EmbeddingModel), (call.AgentKey, call.Source, call.Outcome, call.Model));
        Assert.Equal("Embedded 1 passages of 1 docs; removed 0.", call.Summary);
    }

    [Fact]
    public async Task A_provider_failure_is_recorded_and_the_passages_are_tried_again_next_time()
    {
        var ai = Kit();
        Write("a.md", "# A\nOne passage.");
        ai.Provider.EmbeddingsFail = true;
        var indexer = Indexer(ai, out _);

        var failed = await indexer.IndexAsync(_root, CancellationToken.None);
        ai.Provider.EmbeddingsFail = false;
        var retried = await indexer.IndexAsync(_root, CancellationToken.None);

        Assert.Equal((0, 0), failed);
        Assert.Equal((1, 0), retried);
        Assert.Contains(await ai.Db.AiCalls.ToListAsync(), c => c.Outcome == AiCallOutcome.Failed && c.Error.Contains("http 503"));
    }

    [Fact]
    public async Task A_passage_the_screening_refuses_is_kept_without_a_vector_and_not_sent_again()
    {
        var ai = Kit();
        Write("a.md", "# A\nThe overall stop is measured per day.\n## B\nA forbidden passage.\n## C\nWalls sit on their own side of spot.");
        ai.Provider.RefusedWord = "forbidden";
        var indexer = Indexer(ai, out var index);

        var first = await indexer.IndexAsync(_root, CancellationToken.None);
        int sent = ai.Provider.Requests.Count;
        var again = await indexer.IndexAsync(_root, CancellationToken.None);
        var (hits, _) = await index.SearchAsync("walls spot", 5, CancellationToken.None);

        Assert.Equal((2, 0), first);
        Assert.Equal((0, 0), again);
        Assert.Equal(sent, ai.Provider.Requests.Count(r => JsonNode.Parse(r.Body)!["input_type"]!.GetValue<string>() == "passage"));
        Assert.Equal(new[] { true, false, true }, (await ai.Db.AiDocChunks.OrderBy(c => c.Ordinal).ToListAsync()).Select(c => c.Embedding.Length > 0));
        var call = await ai.Db.AiCalls.SingleAsync();
        Assert.Equal(AiCallOutcome.Ok, call.Outcome);
        Assert.Contains("1 the provider's content screening refused", call.Summary);
        Assert.Equal(2, hits.Count);
        Assert.DoesNotContain(hits, h => h.Text.Contains("forbidden"));
    }

    [Fact]
    public async Task Without_a_key_or_with_search_off_nothing_is_sent()
    {
        var noKey = Kit(Settings(s => s.ApiKey = ""));
        var off = Kit(Settings(s => s.DocSearchEnabled = false));
        Write("a.md", "# A\nOne passage.");

        Assert.Equal((0, 0), await Indexer(noKey, out _).IndexAsync(_root, CancellationToken.None));
        Assert.Equal((0, 0), await Indexer(off, out _).IndexAsync(_root, CancellationToken.None));
        Assert.Empty(noKey.Provider.Requests);
        Assert.Empty(off.Provider.Requests);
    }

    // ---------- searching ----------

    [Fact]
    public async Task A_search_returns_the_closest_passages_best_first()
    {
        var ai = Kit();
        Write("modules/risk.md", "# Risk\n## Overall stop\noverall stop loss measured per day net of charges");
        Write("modules/chain.md", "# Chain\n## Walls\noption chain walls put wall call wall");
        var indexer = Indexer(ai, out var index);
        await indexer.IndexAsync(_root, CancellationToken.None);

        var (hits, byWords) = await index.SearchAsync("how is the overall stop loss measured", 2, CancellationToken.None);

        Assert.False(byWords);
        Assert.Equal("modules/risk.md", hits[0].Path);
        Assert.Equal("Risk › Overall stop", hits[0].Heading);
        Assert.True(hits[0].Score > hits[1].Score);
        Assert.Equal("query", JsonNode.Parse(ai.Provider.Requests[^1].Body)!["input_type"]!.GetValue<string>());
    }

    [Fact]
    public async Task While_the_model_fails_the_docs_as_they_are_now_are_found_by_their_words()
    {
        var ai = Kit();
        Write("modules/risk.md", "# Risk\n## Overall stop\nThe overall stop loss is measured per day, net of charges.");
        Write("modules/chain.md", "# Chain\n## Walls\nThe put wall and the call wall come from open interest.");
        ai.Provider.EmbeddingsFail = true;
        var indexer = Indexer(ai, out var index);
        await indexer.IndexAsync(_root, CancellationToken.None);

        var (hits, byWords) = await index.SearchAsync("how are stops measured?", 5, CancellationToken.None);
        var status = await index.StatusAsync(CancellationToken.None);
        var tool = await new SearchDocsTool(index).RunAsync(AiToolArgs.Parse("""{"query":"how are stops measured?"}"""), CancellationToken.None);

        Assert.True(byWords);
        Assert.Equal("modules/risk.md", Assert.Single(hits).Path);
        Assert.InRange(hits[0].Score, 0.01, 1.0);
        Assert.Equal((2, 2), (status.Passages, status.Waiting));
        Assert.Contains("not meaning", System.Text.Json.JsonSerializer.Serialize(tool.Data));
        Assert.Contains("wait for the model", (await ai.Db.AiCalls.SingleAsync()).Summary);
    }

    [Fact]
    public async Task A_model_that_stops_answering_is_not_asked_by_every_search_and_meaning_comes_back_when_it_answers()
    {
        var ai = Kit();
        Write("modules/risk.md", "# Risk\nThe overall stop loss is measured per day.");
        var indexer = Indexer(ai, out var index);
        await indexer.IndexAsync(_root, CancellationToken.None);
        ai.Provider.EmbeddingsFail = true;

        bool first = (await index.SearchAsync("overall stop", 5, CancellationToken.None)).ByWords;
        int asked = ai.Provider.Requests.Count;
        var second = await index.SearchAsync("overall stop", 5, CancellationToken.None);
        int askedAgain = ai.Provider.Requests.Count;

        // The indexer always asks: its next passage finds the model well again.
        ai.Provider.EmbeddingsFail = false;
        Write("modules/chain.md", "# Chain\nWalls sit on their own side of spot.");
        await indexer.IndexAsync(_root, CancellationToken.None);
        var back = await index.SearchAsync("overall stop", 5, CancellationToken.None);

        Assert.True(first);
        Assert.True(second.ByWords);
        Assert.Equal("modules/risk.md", Assert.Single(second.Hits).Path);
        Assert.Equal(asked, askedAgain);
        Assert.False(back.ByWords);
        Assert.Equal(0, (await index.StatusAsync(CancellationToken.None)).Waiting);
    }

    [Fact]
    public async Task The_page_says_whether_the_model_answers_and_when_it_last_did()
    {
        var ai = Kit();
        async Task<AiEmbeddingStateDto> State(AiEmbedder embedder) => Assert.IsType<AiEmbeddingsDto>(Assert.IsType<OkObjectResult>(
            await ai.Controller().Embeddings(embedder, CancellationToken.None)).Value).State;
        AiCall Row(DateTime at, string outcome, string error) => new()
        {
            AgentKey = AiCatalog.DocIndex, Tier = "embed", Model = outcome == AiCallOutcome.Ok ? AiCatalog.EmbeddingModel : "", Outcome = outcome,
            Error = error, CreatedUtc = at, CompletedUtc = at,
        };
        var worked = new DateTime(2026, 12, 12, 4, 0, 0, DateTimeKind.Utc);

        var neverAsked = await State(ai.Embedder);
        ai.Db.AiCalls.Add(Row(worked, AiCallOutcome.Ok, ""));
        await ai.Db.SaveChangesAsync();
        ai.Db.AiCalls.Add(Row(worked.AddDays(1), AiCallOutcome.Failed, "http 400: DEGRADED"));
        await ai.Db.SaveChangesAsync();
        var down = await State(ai.Embedder);
        await ai.Embedder.EmbedAsync(AiCatalog.EmbeddingModel, ["hello"], "query", CancellationToken.None);
        var back = await State(ai.Embedder);

        Assert.True(neverAsked.Working);
        Assert.Equal((false, worked, "http 400: DEGRADED"), (down.Working, down.LastWorkedUtc, down.Error));
        Assert.True(back.Working);
        Assert.True(back.LastWorkedUtc > worked);
    }

    // ---------- searching by words ----------

    [Fact]
    public void Words_are_matched_without_their_endings_and_a_name_by_its_parts()
    {
        Assert.Equal(new[] { "stop", "stop", "stop" }, AiWordSearch.Words("stops stopped stopping"));
        Assert.Equal(AiWordSearch.Words("charges"), AiWordSearch.Words("charged"));
        Assert.Equal(new[] { "trendrider", "trend", "rider" }, AiWordSearch.Words("What is TrendRider?"));
        Assert.Empty(AiWordSearch.Words("how is it, and why?"));
    }

    [Fact]
    public void A_rare_word_outranks_a_common_one_and_a_text_sharing_no_word_is_left_out()
    {
        var search = new AiWordSearch(["The desk stops at the close.", "The desk trades options.", "The Muhurat session on the desk.", "Weekly expiry."]);

        var found = search.Search("Muhurat desk");

        Assert.Equal(2, found[0].Index);
        Assert.Equal(new[] { 0, 1, 2 }, found.Select(f => f.Index).Order());
        Assert.All(found, f => Assert.InRange(f.Score, 0.0, 1.0));
        Assert.Empty(search.Search("the"));
        Assert.Empty(new AiWordSearch([]).Search("desk"));
    }

    [Fact]
    public async Task The_tool_says_so_when_the_docs_are_not_indexed_yet()
    {
        var ai = Kit();
        Indexer(ai, out var index);

        var output = await new SearchDocsTool(index).RunAsync(AiToolArgs.Parse("""{"query":"kill switch"}"""), CancellationToken.None);

        Assert.Equal(0, output.Rows);
        Assert.Contains("not indexed yet", System.Text.Json.JsonSerializer.Serialize(output.Data));
    }

    private void Write(string relative, string text)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private AiDocIndexer Indexer(Services ai, out AiDocIndex index)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => NewDb(_dbName));
        services.AddSingleton(ai.Client);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        index = new AiDocIndex(scopes, ai.Client);
        return new AiDocIndexer(scopes, index, RecapClockTests.Inert<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>.Create(), ai.Options,
            NullLogger<AiDocIndexer>.Instance);
    }
}
