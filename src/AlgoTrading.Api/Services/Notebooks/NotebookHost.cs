// src/AlgoTrading.Api/Services/Notebooks/NotebookHost.cs
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace AlgoTrading.Api.Services.Notebooks;

/// <summary>Runs a notebook's cells and gives back what happens, one JSON line at a time.</summary>
/// <remarks>The seam the tests replace. Cancelling ends the run and its box before the enumeration ends.</remarks>
public interface INotebookHost
{
    IAsyncEnumerable<string> RunAsync(string request, CancellationToken cancellationToken);
}

/// <summary>
/// <c>python notebook_box/host.py</c>: the trusted side of a run. It starts the locked box, answers the box's requests
/// for candles from a read-only connection, and enforces the limits.
/// </summary>
/// <remarks>
/// The run is wanted for as long as the host's stdin is open. Closing it is how a run is stopped, and it closes by
/// itself if this API dies, so no box is ever left working for nobody. Killing the host outright would leave the box
/// to its own time limit, so that is only the last resort.
/// </remarks>
public sealed class NotebookHostProcess(PythonEngineLocator engine, ILogger<NotebookHostProcess> logger) : INotebookHost
{
    /// <summary>Longer than the host's own limit for a run (180 s): only a host that hangs meets it.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(240);

    private static readonly TimeSpan Goodbye = TimeSpan.FromSeconds(15);

    public async IAsyncEnumerable<string> RunAsync(string request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = StartInfo() };
        process.Start();
        var complaints = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var stop = cancellationToken.Register(() => HangUp(process));
        using var limit = new CancellationTokenSource(Longest);
        try
        {
            await process.StandardInput.WriteLineAsync(request.AsMemory(), limit.Token);
            await process.StandardInput.FlushAsync(limit.Token);
            // Read on after a stop: the host says how the run ended, and then closes.
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
                yield return line;
        }
        finally
        {
            HangUp(process);
            await EndAsync(process);
            var said = await complaints;
            if (said.Length > 0) logger.LogWarning("The notebook host said: {Said}", said.Length > 2000 ? said[^2000..] : said);
        }
    }

    private ProcessStartInfo StartInfo()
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
        info.ArgumentList.Add(engine.ScriptPath("notebook_box", "host.py"));
        info.Environment["PYTHONPATH"] = engine.EngineDirectory;
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        return info;
    }

    private static void HangUp(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // It went first.
        }
    }

    private async Task EndAsync(Process process)
    {
        try
        {
            using var patience = new CancellationTokenSource(Goodbye);
            await process.WaitForExitAsync(patience.Token);
        }
        catch (OperationCanceledException)
        {
            logger.LogError("The notebook host did not end when told to; it was killed.");
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
            {
                logger.LogDebug(ex, "The notebook host was already gone.");
            }
        }
    }
}
