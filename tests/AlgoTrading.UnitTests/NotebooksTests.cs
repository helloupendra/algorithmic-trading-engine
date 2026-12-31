using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Services.Notebooks;
using AlgoTrading.Contracts.Notebook;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static AlgoTrading.UnitTests.DeskWriteAccessTests;

namespace AlgoTrading.UnitTests;

/// <summary>
/// /api/Notebooks through the API's own policies: who may use it, that a save never overwrites a newer one, and a run
/// from the button to its saved results. The Python host is a script of lines (its own tests are test_notebook_box.py).
/// </summary>
public class NotebooksTests
{
    private const string Body = """
        {"title":"First break","version":1,"cells":[
          {"id":"n1","kind":"note","source":"# Idea"},
          {"id":"d1","kind":"data","source":"nifty = fno.futures(\"NIFTY\", \"5m\", \"2026-12-01\")"},
          {"id":"p1","kind":"python","source":"nifty.head(3)"},
          {"id":"p2","kind":"python","source":"1 / 0"}]}
        """;

    public static TheoryData<string, string, string?> Endpoints => new()
    {
        { "GET", "/api/Notebooks", null },
        { "POST", "/api/Notebooks", Body },
        { "GET", "/api/Notebooks/1", null },
        { "PUT", "/api/Notebooks/1", Body },
        { "DELETE", "/api/Notebooks/1", null },
        { "POST", "/api/Notebooks/1/run", """{"version":1}""" },
        { "GET", "/api/Notebooks/1/run", null },
        { "DELETE", "/api/Notebooks/1/run", null },
    };

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task Only_an_admin_reaches_a_notebook(string method, string path, string? body)
    {
        await using var desk = await NotebookDesk.StartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, await desk.Host.SendAsync(method, path, body, userId: null));
        Assert.Equal(HttpStatusCode.Forbidden, await desk.Host.SendAsync(method, path, body, TraderId));
        Assert.Equal(HttpStatusCode.Forbidden, await desk.Host.SendAsync(method, path, body, ServiceId));
        Assert.Empty(desk.Python.Requests);
    }

    [Fact]
    public async Task A_notebook_is_kept_as_it_was_written()
    {
        await using var desk = await NotebookDesk.StartAsync();
        var made = await desk.JsonAsync("POST", "/api/Notebooks", Body, HttpStatusCode.Created);
        var read = await desk.JsonAsync("GET", $"/api/Notebooks/{made.GetProperty("id").GetInt64()}", null);

        Assert.Equal("First break", read.GetProperty("title").GetString());
        Assert.Equal(1, read.GetProperty("version").GetInt32());
        Assert.Equal(["note", "data", "python", "python"], read.GetProperty("cells").EnumerateArray().Select(c => c.GetProperty("kind").GetString()));
        Assert.Equal("nifty.head(3)", read.GetProperty("cells")[2].GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("ranUtc").ValueKind);
    }

    [Fact]
    public async Task Of_two_windows_the_second_to_save_is_told_and_changes_nothing()
    {
        await using var desk = await NotebookDesk.StartAsync();
        await desk.JsonAsync("POST", "/api/Notebooks", Body, HttpStatusCode.Created);

        var first = await desk.JsonAsync("PUT", "/api/Notebooks/1", Body.Replace("First break", "Mine"));
        Assert.Equal(2, first.GetProperty("version").GetInt32());

        var refused = await desk.JsonAsync("PUT", "/api/Notebooks/1", Body.Replace("First break", "Stale"), HttpStatusCode.Conflict);
        Assert.Equal(2, refused.GetProperty("version").GetInt32());
        Assert.Equal("Mine", (await desk.JsonAsync("GET", "/api/Notebooks/1", null)).GetProperty("title").GetString());

        // Nor does it run code that is not what its page shows.
        await desk.JsonAsync("POST", "/api/Notebooks/1/run", """{"version":1}""", HttpStatusCode.Conflict);
        Assert.Empty(desk.Python.Requests);
    }

    [Theory]
    [InlineData("""{"title":"x"}""", "cells is required")]
    [InlineData("""{"title":"x","cells":[{"id":"a","kind":"shell","source":"ls"}]}""", "not 'shell'")]
    [InlineData("""{"title":"x","cells":[{"id":"a","kind":"note","source":""},{"id":"a","kind":"note","source":""}]}""", "id of its own")]
    [InlineData("""{"title":"x","cells":[{"id":"../a","kind":"note","source":""}]}""", "id of its own")]
    public async Task What_is_not_a_notebook_is_refused(string body, string words)
    {
        await using var desk = await NotebookDesk.StartAsync();
        var refused = await desk.JsonAsync("POST", "/api/Notebooks", body, HttpStatusCode.BadRequest);
        Assert.Contains(words, refused.GetRawText());
    }

    [Fact]
    public async Task A_cell_runs_with_the_code_above_it_and_its_result_is_saved()
    {
        await using var desk = await NotebookDesk.StartAsync();
        await desk.JsonAsync("POST", "/api/Notebooks", Body, HttpStatusCode.Created);

        await desk.JsonAsync("POST", "/api/Notebooks/1/run", """{"version":1,"through":"p1"}""", HttpStatusCode.Accepted);
        desk.Python.Say("""{"t":"start","cell":"d1"}""");
        desk.Python.Say("""{"t":"out","cell":"d1","out":{"k":"data","ok":true,"text":"75 candles, 1 day, nothing missing.","note":""}}""");
        await desk.Until("/api/Notebooks/1/run?from=1", p => p.GetProperty("events").GetArrayLength() == 1 && p.GetProperty("running").GetBoolean());

        // One at a time, and the page opened now learns that a run is on.
        await desk.JsonAsync("POST", "/api/Notebooks/1/run", """{"version":1}""", HttpStatusCode.Conflict);
        Assert.Equal(JsonValueKind.String, (await desk.JsonAsync("GET", "/api/Notebooks/1", null)).GetProperty("runId").ValueKind);

        desk.Python.Say("""{"t":"end","cell":"d1","ok":true,"ms":120}""", """{"t":"start","cell":"p1"}""", """{"t":"end","cell":"p1","ok":true,"ms":5}""",
            """{"t":"done","ok":true,"ms":900,"error":null}""");
        desk.Python.HangUp();
        await desk.Until("/api/Notebooks/1/run", p => !p.GetProperty("running").GetBoolean());

        var sent = JsonDocument.Parse(Assert.Single(desk.Python.Requests)).RootElement.GetProperty("cells");
        Assert.Equal(["d1", "p1"], sent.EnumerateArray().Select(c => c.GetProperty("id").GetString()));   // no note, and nothing below it

        var after = await desk.JsonAsync("GET", "/api/Notebooks/1", null);
        Assert.Equal((1, 900, true), (after.GetProperty("version").GetInt32(), after.GetProperty("ranMs").GetInt32(), after.GetProperty("ranOk").GetBoolean()));
        var outputs = after.GetProperty("outputs");
        var d1 = outputs.GetProperty("cells").GetProperty("d1");
        Assert.Equal("75 candles, 1 day, nothing missing.", d1.GetProperty("outs")[0].GetProperty("text").GetString());
        Assert.Equal(1, outputs.GetProperty("cells").GetProperty("p1").GetProperty("at").GetInt32());
        Assert.Equal("nifty.head(3)", outputs.GetProperty("runs").GetProperty(d1.GetProperty("run").GetString()!).GetProperty("sources")[1].GetString());
    }

    [Fact]
    public async Task A_save_in_the_middle_of_a_run_keeps_both_the_cells_and_the_results()
    {
        await using var desk = await NotebookDesk.StartAsync();
        await desk.JsonAsync("POST", "/api/Notebooks", Body, HttpStatusCode.Created);
        await desk.JsonAsync("POST", "/api/Notebooks/1/run", """{"version":1,"through":"d1"}""", HttpStatusCode.Accepted);
        await desk.JsonAsync("PUT", "/api/Notebooks/1", Body.Replace("# Idea", "# Changed"));
        desk.Python.Say("""{"t":"end","cell":"d1","ok":true,"ms":1}""", """{"t":"done","ok":true,"ms":2,"error":null}""");
        desk.Python.HangUp();
        await desk.Until("/api/Notebooks/1/run", p => !p.GetProperty("running").GetBoolean());

        var after = await desk.JsonAsync("GET", "/api/Notebooks/1", null);
        Assert.Equal("# Changed", after.GetProperty("cells")[0].GetProperty("source").GetString());
        Assert.True(after.GetProperty("outputs").GetProperty("cells").TryGetProperty("d1", out _));
    }

    [Fact]
    public async Task Stop_ends_the_run_and_the_next_one_can_start()
    {
        await using var desk = await NotebookDesk.StartAsync();
        await desk.JsonAsync("POST", "/api/Notebooks", Body, HttpStatusCode.Created);
        await desk.JsonAsync("POST", "/api/Notebooks/1/run", """{"version":1}""", HttpStatusCode.Accepted);
        Assert.Equal(HttpStatusCode.NoContent, await desk.Host.SendAsync("DELETE", "/api/Notebooks/1/run", null, AdminId));
        await desk.Until("/api/Notebooks/1/run", p => !p.GetProperty("running").GetBoolean());
        await desk.JsonAsync("POST", "/api/Notebooks/1/run", """{"version":1}""", HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Where_there_is_no_box_the_run_says_so_and_old_results_stay()
    {
        await using var desk = await NotebookDesk.StartAsync();
        await desk.JsonAsync("POST", "/api/Notebooks", Body, HttpStatusCode.Created);
        await desk.JsonAsync("POST", "/api/Notebooks/1/run", """{"version":1}""", HttpStatusCode.Accepted);
        desk.Python.Say("""{"t":"done","ok":false,"ms":0,"error":"The locked box did not start."}""");
        desk.Python.HangUp();
        var ended = await desk.Until("/api/Notebooks/1/run", p => !p.GetProperty("running").GetBoolean());
        Assert.Equal("The locked box did not start.", ended.GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, (await desk.JsonAsync("GET", "/api/Notebooks/1", null)).GetProperty("ranUtc").ValueKind);
    }

    [Fact]
    public void A_cell_the_run_never_reached_keeps_no_old_result()
    {
        NotebookCell[] cells = [new("a", "python", "1"), new("b", "python", "2"), new("c", "python", "3")];
        var first = Ran(cells, "a", "b", "c");
        var outputs = NotebookCells.After(new(), cells, first);
        Assert.Equal(["a", "b", "c"], outputs.Cells.Keys.Order());

        // Asked for a and b; a failed. c was not asked for, so what it made before is still what it made.
        var second = Ran(cells[..2], "a");
        outputs = NotebookCells.After(outputs, cells, second);
        Assert.Equal(["a", "c"], outputs.Cells.Keys.Order());
        Assert.Equal((second.Id, first.Id), (outputs.Cells["a"].Run, outputs.Cells["c"].Run));
        Assert.Equal(2, outputs.Runs.Count);

        // A cell that was deleted takes its result with it, and a run nothing refers to is forgotten.
        outputs = NotebookCells.After(outputs, cells[..1], Ran(cells[..1], "a"));
        Assert.Equal("a", Assert.Single(outputs.Cells).Key);
        Assert.Single(outputs.Runs);
    }

    private static NotebookRun Ran(NotebookCell[] cells, params string[] ended)
    {
        var run = new NotebookRun(1, cells);
        foreach (var id in ended) run.Add(JsonDocument.Parse($$"""{"t":"end","cell":"{{id}}","ok":true,"ms":1}""").RootElement.Clone());
        return run;
    }

    /// <summary>A Python that says what the test tells it to.</summary>
    private sealed class ScriptedPython : INotebookHost
    {
        private Channel<string> _lines = Channel.CreateUnbounded<string>();

        public ConcurrentQueue<string> Requests { get; } = new();

        public void Say(params string[] lines)
        {
            foreach (var line in lines) _lines.Writer.TryWrite(line);
        }

        public void HangUp() => _lines.Writer.TryComplete();

        public async IAsyncEnumerable<string> RunAsync(string request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            await foreach (var line in _lines.Reader.ReadAllAsync(cancellationToken)) yield return line;
            _lines = Channel.CreateUnbounded<string>();
        }
    }

    private sealed class NotebookDesk(Host host, ScriptedPython python) : IAsyncDisposable
    {
        public Host Host { get; } = host;
        public ScriptedPython Python { get; } = python;

        public static async Task<NotebookDesk> StartAsync()
        {
            var python = new ScriptedPython();
            var root = new InMemoryDatabaseRoot();
            var database = $"notebooks-{Guid.NewGuid():N}";
            return new NotebookDesk(await Host.StartAsync<NotebooksController>(s =>
            {
                s.AddDbContext<TradingDbContext>(o => o.UseInMemoryDatabase(database, root));
                s.AddSingleton(EveryModuleGranted.Create());
                s.AddMemoryCache();
                s.AddSingleton<INotebookHost>(python);
                s.AddSingleton<NotebookRunner>();
            }), python);
        }

        public async Task<JsonElement> JsonAsync(string method, string path, string? body, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var response = await Host.ExchangeAsync(method, path, body, AdminId);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"{method} {path} answered {(int)response.StatusCode}: {text}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        public async Task<JsonElement> Until(string path, Func<JsonElement, bool> met)
        {
            for (int i = 0; i < 400; i++)
            {
                var answer = await JsonAsync("GET", path, null);
                if (met(answer)) return answer;
                await Task.Delay(25);
            }

            throw new Xunit.Sdk.XunitException($"{path} never got there.");
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }
}
