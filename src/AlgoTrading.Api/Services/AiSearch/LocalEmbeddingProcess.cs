using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AlgoTrading.Infrastructure.Ai;

namespace AlgoTrading.Api.Services.AiSearch;

/// <summary>
/// <c>python tools/embed_texts.py</c>, kept running while it is used: loading the model takes seconds, a question
/// milliseconds.
/// </summary>
/// <remarks>
/// <para>
/// Started on the first text and stopped after <see cref="IdleFor"/> without one, which gives its memory (about
/// 800 MB after long passages) back. It ends when its stdin closes, so none outlives this API, however the API ends.
/// </para>
/// <para>
/// One request at a time. A request that was not answered (too slow, cancelled, a broken pipe) leaves the helper in
/// the middle of something, so it is killed and the next request starts a new one: an answer can never be read as the
/// answer to another question.
/// </para>
/// </remarks>
public sealed class LocalEmbeddingProcess(PythonEngineLocator engine, ILogger<LocalEmbeddingProcess> logger)
    : ILocalEmbeddingHost, IDisposable
{
    /// <summary>The model's folder in the weights' cache, and the revision tools/embed_texts.py reads (a test holds the two together).</summary>
    private const string ModelFolder = "models--BAAI--bge-small-en-v1.5", Revision = "5c38ec7c405ec4b44b94cc5a9bb96e735b38267a";

    /// <summary>How long without a request before the helper is put away. Settable for the tests.</summary>
    public TimeSpan IdleFor { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Loading torch and the model on a busy server. Settable for the tests.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(90);

    private readonly SemaphoreSlim _one = new(1, 1);
    private Process? _process;
    private Timer? _idle;
    private volatile string _lastSaid = string.Empty;
    private bool _disposed;

    public bool Installed => File.Exists(Path.GetFullPath(Path.Combine(
        engine.EngineDirectory, "..", "..", "data", "models", "huggingface", ModelFolder, "snapshots", Revision, "model.safetensors")));

    public async Task<string> AskAsync(string request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is null or { HasExited: true })
            {
                Stop();
                await StartAsync(cancellationToken);
            }

            string answer = await ExchangeAsync(request, timeout, cancellationToken);
            _idle ??= new Timer(_ => StopWhenIdle());
            _idle.Change(IdleFor, Timeout.InfiniteTimeSpan);
            return answer;
        }
        catch
        {
            Stop();
            throw;
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task StartAsync(CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo
        {
            FileName = engine.PythonExecutable,
            WorkingDirectory = engine.EngineDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add(engine.ScriptPath("tools", "embed_texts.py"));
        info.Environment["PYTHONPATH"] = engine.EngineDirectory;
        info.Environment["PYTHONIOENCODING"] = "utf-8";

        var clock = Stopwatch.StartNew();
        _lastSaid = string.Empty;
        try
        {
            _process = Process.Start(info) ?? throw new AiAttemptFailedException("the embedding helper did not start");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new AiAttemptFailedException($"the embedding helper did not start ({ex.Message})");
        }

        // Drained all along: a full pipe would block it. The last line says why when it goes away.
        _process.ErrorDataReceived += (_, said) =>
        {
            if (string.IsNullOrWhiteSpace(said.Data)) return;
            _lastSaid = said.Data.Trim();
            logger.LogDebug("The embedding helper said: {Said}", _lastSaid);
        };
        _process.BeginErrorReadLine();

        string ready = await ExchangeAsync(null, StartTimeout, cancellationToken);
        if (!ready.StartsWith("{\"ready\"", StringComparison.Ordinal)) throw new AiAttemptFailedException($"the embedding helper did not start: {Cut(ready)}");
        logger.LogInformation("The desk's embedding model is loaded (pid {Pid}, {Seconds:0.0} s): {Ready}", _process.Id, clock.Elapsed.TotalSeconds, ready);
    }

    /// <summary>Writes a line (none for the greeting) and reads the next one, or says why there is none.</summary>
    private async Task<string> ExchangeAsync(string? request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var process = _process!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            if (request is not null)
            {
                await process.StandardInput.WriteLineAsync(request.AsMemory(), limit.Token);
                await process.StandardInput.FlushAsync(limit.Token);
            }

            return await process.StandardOutput.ReadLineAsync(limit.Token)
                ?? throw new AiAttemptFailedException($"the embedding helper stopped{(_lastSaid.Length > 0 ? $": {Cut(_lastSaid)}" : string.Empty)}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiAttemptFailedException("timeout");
        }
        catch (IOException ex)
        {
            throw new AiAttemptFailedException($"the embedding helper went away ({ex.Message})");
        }
    }

    private void StopWhenIdle()
    {
        // In use this moment: that request sets the timer again when it is done.
        if (!_one.Wait(0)) return;
        try
        {
            if (_process is null) return;
            Stop();
            logger.LogInformation("The desk's embedding model was not used for {Minutes:0} minutes and was put away", IdleFor.TotalMinutes);
        }
        finally
        {
            _one.Release();
        }
    }

    private void Stop()
    {
        var process = _process;
        _process = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            logger.LogDebug(ex, "The embedding helper was already gone");
        }

        process.Dispose();
    }

    private static string Cut(string text) => text.Length <= 200 ? text : text[..200];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idle?.Dispose();
        Stop();
    }
}
