using System.Collections.Concurrent;
using System.Net;

namespace AlgoTrading.Api.Security;

/// <summary>
/// Failed sign-ins counted per account name, on top of the per-address limiter.
/// </summary>
/// <remarks>
/// <para>
/// The address limiter (ten a minute) stops one machine. Someone guessing from many addresses meets no limit at all
/// on one account, and the admin's name is no secret. After <see cref="MaxFailures"/> wrong passwords for one name
/// within <see cref="Window"/>, further sign-ins for that name from outside this host are refused until the window
/// has moved past them. The count is kept per name as typed (trimmed, any case), whether or not such an account
/// exists, so the refusal says nothing about which names are real.
/// </para>
/// <para>
/// The desk's own programs (runners, the pager, Sentinel, the morning job) sign in from this host, on the loopback
/// interface: they are neither counted nor refused. Otherwise a stranger could stop the desk's automation by failing
/// the admin's sign-in on purpose. A person's open session is not touched either; only new sign-ins wait.
/// </para>
/// <para>In memory: a restart forgets the counts, as it forgets the address limiter's.</para>
/// </remarks>
public sealed class SignInThrottle(TimeProvider? time = null)
{
    /// <summary>Wrong passwords for one name, within <see cref="Window"/>, before its sign-ins are refused.</summary>
    public const int MaxFailures = 10;

    /// <summary>How long a failure counts.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <summary>Names kept before the expired ones are swept, so a spray of made-up names cannot grow memory without end.</summary>
    internal const int SweepAbove = 10_000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _failures = new(StringComparer.Ordinal);

    /// <summary>Whether a sign-in from <paramref name="remote"/> is counted at all: every address but this host's own.</summary>
    public static bool Applies(IPAddress? remote) => remote is null || !IPAddress.IsLoopback(remote);

    /// <summary>The name as the count knows it: trimmed and in lower case, so "Admin" and "admin " are one account.</summary>
    public static string Key(string? name) => (name ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>How long until <paramref name="name"/> may try again; null while it may try now.</summary>
    public TimeSpan? RetryAfter(string? name)
    {
        if (!_failures.TryGetValue(Key(name), out var failures)) return null;
        var now = _time.GetUtcNow();
        lock (failures)
        {
            Expire(failures, now);
            if (failures.Count < MaxFailures) return null;
            // The oldest of the last MaxFailures failures leaving the window is what lets the next attempt in.
            var wait = failures.ElementAt(failures.Count - MaxFailures) + Window - now;
            return wait > TimeSpan.Zero ? wait : null;
        }
    }

    /// <summary>A wrong password (or any refused sign-in) for <paramref name="name"/>.</summary>
    public void Failed(string? name)
    {
        var now = _time.GetUtcNow();
        if (_failures.Count > SweepAbove) Sweep(now);
        var failures = _failures.GetOrAdd(Key(name), _ => new Queue<DateTimeOffset>());
        lock (failures)
        {
            Expire(failures, now);
            failures.Enqueue(now);
            // Only the newest MaxFailures decide anything; older ones need not be kept.
            while (failures.Count > MaxFailures) failures.Dequeue();
        }
    }

    /// <summary>A sign-in that succeeded: the failures before it no longer count.</summary>
    public void Succeeded(string? name) => _failures.TryRemove(Key(name), out _);

    private static void Expire(Queue<DateTimeOffset> failures, DateTimeOffset now)
    {
        while (failures.Count > 0 && now - failures.Peek() >= Window) failures.Dequeue();
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var (key, failures) in _failures)
        {
            bool empty;
            lock (failures)
            {
                Expire(failures, now);
                empty = failures.Count == 0;
            }
            if (empty) _failures.TryRemove(key, out _);
        }
    }

    /// <summary>Names currently tracked; for tests.</summary>
    internal int Tracked => _failures.Count;
}
