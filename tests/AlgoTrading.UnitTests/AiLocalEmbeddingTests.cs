using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.AgentMemory;
using AlgoTrading.Api.Services.AiSearch;
using AlgoTrading.Api.Configuration;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Ai;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static AlgoTrading.UnitTests.AiTestKit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The desk's own embedding model: the move to it, that everything new is embedded with it afterwards, and the helper
/// process that holds it.
/// </summary>
public sealed class AiLocalEmbeddingTests : IDisposable
{
    private const string Local = AiCatalog.LocalEmbeddingModel;

    private readonly string _root = Directory.CreateTempSubdirectory("local-embedding-").FullName;
    private readonly string _dbName = Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---------- the move ----------

    [Fact]
    public async Task The_re_embedding_moves_old_memories_and_passages_to_the_desk_s_own_model_and_nothing_else_is_asked()
    {
        var (ai, index) = await DownDeskAsync(s => { s.MemoryMaxItems = 1; s.LocalEmbedding.MemoryMinScore = 0.3; });
        Assert.True((await index.SearchAsync("option chain walls", 2, CancellationToken.None)).ByWords);
        ai.Local.Installed = true;
        Assert.Equal((AiCatalog.EmbeddingModel, Local), (await ai.Embedder.ActiveModelAsync(ai.Db, CancellationToken.None), ai.Embedder.Target));
        int asked = ai.Provider.Requests.Count;

        var result = await new AiReembedder(ai.Db, index).RunAsync("upendra", CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal((Local, 2, 2), (result.Model, result.Memories, result.Passages));
        Assert.All(ai.Db.AiMemories, m => Assert.Equal((Local, true), (m.EmbeddingModel, m.Embedding.Length > 0)));
        Assert.All(ai.Db.AiDocChunks, c => Assert.Equal((Local, true), (c.Model, c.Embedding.Length > 0)));
        Assert.Equal(Local, await ai.Embedder.ActiveModelAsync(ai.Db, CancellationToken.None));

        var (hits, byWords) = await index.SearchAsync("option chain walls", 2, CancellationToken.None);
        Assert.False(byWords);
        Assert.Equal("modules/option_chain.md", hits[0].Path);
        var book = new AiMemoryBook(ai.Db, ai.Client, ai.Options, embedder: ai.Embedder);
        var recalled = await book.RecallAsync(AiCatalog.DeskAssistant, "What are the option chain walls?", CancellationToken.None);
        Assert.Equal("Walls are the strikes with the most open interest.", Assert.Single(recalled).Text);

        // The texts went as passages, the two questions as queries, and NVIDIA was not asked again.
        Assert.Equal(new[] { "passage", "query", "query" }, ai.Local.Requests.Select(r => r.Kind));
        Assert.Equal(asked, ai.Provider.Requests.Count);
        Assert.Empty(ai.Runtime.Requests);
    }

    [Fact]
    public async Task After_the_move_a_new_doc_a_changed_one_and_a_new_memory_are_embedded_with_it()
    {
        var (ai, index) = await DownDeskAsync();
        ai.Local.Installed = true;
        Assert.True((await new AiReembedder(ai.Db, index).RunAsync("upendra", CancellationToken.None)).Ok);
        Write("modules/risk.md", "# Risk\n\nThe overall stop is measured per run now.");
        Write("modules/new.md", "# New page\n\nWritten after the move.");

        var (embedded, removed) = await Indexer(ai, index).IndexAsync(_root, CancellationToken.None);
        var memories = new AiMemoryService(ai.Db, new AiMemoryBook(ai.Db, ai.Client, ai.Options, embedder: ai.Embedder), ai.Options);
        var note = await memories.RememberAsync(AiCatalog.DeskAssistant, "Weekly options expire on Tuesday.", "upendra", "console", CancellationToken.None);

        Assert.Equal((2, 1), (embedded, removed));
        await using var fresh = NewDb(_dbName);
        Assert.Equal(3, await fresh.AiDocChunks.CountAsync());
        Assert.All(fresh.AiDocChunks, c => Assert.Equal((Local, true), (c.Model, c.Embedding.Length > 0)));
        Assert.Equal((Local, true), (note.EmbeddingModel, note.Embedding.Length > 0));
        Assert.Equal(0, (await index.StatusAsync(CancellationToken.None)).Waiting);

        // An edit that changes no text is not embedded again: the vector is already the active model's.
        int asked = ai.Local.Requests.Count;
        await memories.UpdateAsync(note.Id, null, AiMemoryStatus.Retired, "upendra", CancellationToken.None);
        await memories.UpdateAsync(note.Id, null, AiMemoryStatus.Active, "upendra", CancellationToken.None);
        Assert.Equal(asked, ai.Local.Requests.Count);
    }

    [Fact]
    public async Task A_helper_that_dies_part_way_changes_nothing()
    {
        var (ai, index) = await DownDeskAsync();
        ai.Local.Installed = true;
        ai.Local.FailWith = "the embedding helper stopped: MemoryError";

        var result = await new AiReembedder(ai.Db, index).RunAsync("upendra", CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("MemoryError; nothing was changed", result.Error);
        await using var fresh = NewDb(_dbName);
        Assert.DoesNotContain(fresh.AiMemories, m => m.EmbeddingModel == Local);
        Assert.DoesNotContain(fresh.AiDocChunks, c => c.Model == Local);
        Assert.False(await fresh.SystemSettings.AnyAsync(x => x.Key == AiEmbedder.ActiveModelKey));
    }

    [Fact]
    public async Task With_its_files_gone_the_page_says_so_and_search_goes_by_words()
    {
        var (ai, index) = await DownDeskAsync();
        ai.Local.Installed = true;
        await new AiReembedder(ai.Db, index).RunAsync("upendra", CancellationToken.None);

        ai.Local.Installed = false;
        var state = Assert.IsType<AiEmbeddingsDto>(Assert.IsType<OkObjectResult>(
            await ai.Controller().Embeddings(ai.Embedder, CancellationToken.None)).Value);

        Assert.Equal((Local, false, "its files are not on this server"), (state.Active, state.State.Working, state.State.Error));
        Assert.True((await index.SearchAsync("option chain walls", 2, CancellationToken.None)).ByWords);
    }

    [Theory]
    [InlineData("""{"error": "ValueError: too long"}""", "ValueError: too long")]
    [InlineData("""{"vectors": [[0.1, 0.2]], "tokens": 3}""", "do not match the inputs")]
    [InlineData("""{"vectors": [[], []], "tokens": 3}""", "do not match the inputs")]
    [InlineData("Killed", "was not the JSON expected")]
    [InlineData("""{"vectors": [["a"], ["b"]]}""", "was not the JSON expected")]
    public async Task An_answer_that_is_not_the_vectors_asked_for_is_a_failure(string says, string expected)
    {
        var ai = Build();
        ai.Local.Installed = true;
        ai.Local.Says = says;

        var ex = await Assert.ThrowsAsync<AiAttemptFailedException>(() => ai.Embedder.EmbedAsync(Local, ["one", "two"], "passage", CancellationToken.None));

        Assert.Contains(expected, ex.Outcome);
        Assert.False(ai.Embedder.Last!.Ok);
    }

    [Fact]
    public void Switched_off_it_is_not_asked_and_each_model_has_its_own_lowest_similarity()
    {
        var off = Build(Settings(s => s.LocalEmbedding.Enabled = false));
        off.Local.Installed = true;
        Assert.False(off.Embedder.CanEmbed(Local));
        Assert.StartsWith(AiCatalog.BedrockPrefix, off.Embedder.Target);
        Assert.Equal(AiCatalog.EmbeddingModel, AiEmbedder.Resolve(Local, off.Options.CurrentValue));

        var s = Settings();
        Assert.Equal(s.LocalEmbedding.MemoryMinScore, s.MemoryMinScoreFor(Local));
        Assert.Equal(s.MemoryMinScore, s.MemoryMinScoreFor(AiCatalog.EmbeddingModel));
        Assert.True(s.LocalEmbedding.MemoryMinScore > s.MemoryMinScore);
        Assert.True(AiCatalog.IsEmbeddingModel(Local));
        Assert.Equal(AiCatalog.LocalProviderName, AiCatalog.ProviderOf(Local));
    }

    [Fact]
    public void The_container_gives_the_embedder_the_desk_s_own_model_and_starts_nothing()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => NewDb());
        services.AddAi(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        // As Program.cs registers them.
        services.AddSingleton<ILocalEmbeddingHost>(new FakeLocalModel { Installed = true });
        services.AddSingleton<LocalEmbeddingClient>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var embedder = provider.GetRequiredService<AiEmbedder>();

        Assert.Equal((Local, (string?)null), (embedder.Target, embedder.TargetProblem));
        Assert.Same(embedder, provider.GetRequiredService<AiDocIndex>().Embedder);
        Assert.Empty(((FakeLocalModel)provider.GetRequiredService<ILocalEmbeddingHost>()).Requests);
    }

    // ---------- the helper process ----------

    /// <summary>Answers each request with its own pid, so a test sees which process answered.</summary>
    private const string Answers = """
        import json, os, sys, time
        print(json.dumps({"ready": True}), flush=True)
        for line in sys.stdin:
            if "die" in line:
                print("MemoryError", file=sys.stderr, flush=True)
                sys.exit(1)
            if "slow" in line:
                time.sleep(30)
            print(json.dumps({"pid": os.getpid(), "asked": line.strip()}), flush=True)
        """;

    [Fact]
    public async Task One_helper_answers_every_request_and_ends_with_the_api()
    {
        var helper = Helper(Answers);
        string first = await helper.AskAsync("one", TimeSpan.FromSeconds(20), CancellationToken.None);
        string second = await helper.AskAsync("two é", TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal("two é", Field(second, "asked"));
        Assert.Equal(Field(first, "pid"), Field(second, "pid"));
        helper.Dispose();
        await GoneAsync(int.Parse(Field(first, "pid")));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => helper.AskAsync("three", TimeSpan.FromSeconds(20), CancellationToken.None));
    }

    [Fact]
    public async Task A_helper_that_died_or_did_not_answer_in_time_is_replaced_and_its_late_answer_is_never_read()
    {
        using var helper = Helper(Answers);
        int first = int.Parse(Field(await helper.AskAsync("one", TimeSpan.FromSeconds(20), CancellationToken.None), "pid"));

        var late = await Assert.ThrowsAsync<AiAttemptFailedException>(() => helper.AskAsync("slow", TimeSpan.FromMilliseconds(300), CancellationToken.None));
        Assert.Equal("timeout", late.Outcome);
        await GoneAsync(first);
        string after = await helper.AskAsync("after", TimeSpan.FromSeconds(20), CancellationToken.None);
        Assert.Equal("after", Field(after, "asked"));
        Assert.NotEqual(first, int.Parse(Field(after, "pid")));

        var died = await Assert.ThrowsAsync<AiAttemptFailedException>(() => helper.AskAsync("die", TimeSpan.FromSeconds(20), CancellationToken.None));
        Assert.StartsWith("the embedding helper stopped", died.Outcome);
        Assert.Equal("again", Field(await helper.AskAsync("again", TimeSpan.FromSeconds(20), CancellationToken.None), "asked"));
    }

    [Fact]
    public async Task A_helper_not_used_is_put_away_and_the_next_request_starts_another()
    {
        using var helper = Helper(Answers, idleFor: TimeSpan.FromMilliseconds(200));
        int first = int.Parse(Field(await helper.AskAsync("one", TimeSpan.FromSeconds(20), CancellationToken.None), "pid"));

        await GoneAsync(first);
        Assert.Equal("two", Field(await helper.AskAsync("two", TimeSpan.FromSeconds(20), CancellationToken.None), "asked"));
    }

    [Fact]
    public async Task A_helper_that_cannot_start_says_why()
    {
        using var helper = Helper("""print('{"error": "the model is not on this machine"}')""");

        var ex = await Assert.ThrowsAsync<AiAttemptFailedException>(() => helper.AskAsync("one", TimeSpan.FromSeconds(20), CancellationToken.None));

        Assert.Contains("the model is not on this machine", ex.Outcome);
        Assert.False(helper.Installed);
        string weights = Path.Combine(_root, "data", "models", "huggingface", "models--BAAI--bge-small-en-v1.5", "snapshots", "5c38ec7c405ec4b44b94cc5a9bb96e735b38267a");
        Directory.CreateDirectory(weights);
        File.WriteAllText(Path.Combine(weights, "model.safetensors"), "weights");
        Assert.True(helper.Installed);
    }

    // ---------- helpers ----------

    /// <summary>A desk whose NVIDIA model answers nothing: two memories and two docs, none with a vector.</summary>
    private async Task<(Services Ai, AiDocIndex Index)> DownDeskAsync(Action<AiSettings>? tweak = null)
    {
        var ai = Build(Settings(tweak), NewDb(_dbName));
        ai.Provider.EmbeddingsFail = true;
        var now = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        ai.Db.AiMemories.AddRange(
            new AiMemory { AgentKey = AiCatalog.DeskAssistant, Text = "Walls are the strikes with the most open interest.", CreatedUtc = now, UpdatedUtc = now },
            // Embedded by a model NVIDIA has retired.
            new AiMemory
            {
                AgentKey = AiCatalog.DeskAssistant, Text = "Net P&L is after charges.", CreatedUtc = now, UpdatedUtc = now,
                Embedding = [1f, 2f], EmbeddingModel = "nvidia/nemotron-3-embed-1b",
            });
        await ai.Db.SaveChangesAsync();
        Write("modules/option_chain.md", "# Option chain walls\n\nThe option chain walls are the strikes with the most open interest.");
        Write("modules/risk.md", "# Risk\n\nThe overall stop is measured per day.");

        var services = new ServiceCollection();
        services.AddScoped(_ => NewDb(_dbName));
        _scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var index = new AiDocIndex(_scopes, ai.Client, ai.Embedder);
        await Indexer(ai, index).IndexAsync(_root, CancellationToken.None);
        return (ai, index);
    }

    private IServiceScopeFactory _scopes = null!;

    private AiDocIndexer Indexer(Services ai, AiDocIndex index) =>
        new(_scopes, index, RecapClockTests.Inert<IWebHostEnvironment>.Create(), ai.Options, NullLogger<AiDocIndexer>.Instance);

    private void Write(string relative, string text)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private LocalEmbeddingProcess Helper(string script, TimeSpan? idleFor = null)
    {
        string engine = Path.Combine(_root, "src", "engine");
        Write("src/engine/tools/embed_texts.py", script);
        var options = new StrategyRunnerOptions { EngineDirectory = engine, PythonExecutable = OperatingSystem.IsWindows() ? "python" : "python3" };
        return new LocalEmbeddingProcess(
            new PythonEngineLocator(Microsoft.Extensions.Options.Options.Create(options), RecapClockTests.Inert<IWebHostEnvironment>.Create()),
            NullLogger<LocalEmbeddingProcess>.Instance) { IdleFor = idleFor ?? TimeSpan.FromMinutes(15), StartTimeout = TimeSpan.FromSeconds(20) };
    }

    private static string Field(string json, string name) => System.Text.Json.Nodes.JsonNode.Parse(json)![name]!.ToString();

    private static async Task GoneAsync(int pid)
    {
        for (int i = 0; i < 100; i++)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (process.HasExited) return;
            }
            catch (ArgumentException)
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"process {pid} is still running");
    }
}
