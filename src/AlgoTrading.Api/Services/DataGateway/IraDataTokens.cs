using System.Security.Cryptography;
using System.Text;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>A data token as the admin lists it: never the token, which is shown once, when it is made.</summary>
public sealed record IraDataTokenView(
    long Id,
    string Label,
    string CreatedBy,
    DateTime CreatedUtc,
    DateTime? ExpiresUtc,
    DateTime? LastUsedUtc,
    DateTime? RevokedUtc,
    string? RevokedBy,
    string State,
    IReadOnlyList<string> Scopes);

/// <summary>A new data token: its row, and the token itself, which exists only in this answer.</summary>
public sealed record IraDataTokenMade(IraDataTokenView Token, string Secret);

/// <summary>What a data token opened as: its row id, label and scopes. It names no person and holds no role.</summary>
public sealed record IraDataCaller(long TokenId, string Label, IReadOnlyList<string> Scopes);

/// <summary>Why a data token was refused, for the 401's wording; a guesser learns nothing from it.</summary>
public enum IraDataRefusal
{
    None,

    /// <summary>Not a token's shape, unknown, revoked, or its maker is no longer an active admin.</summary>
    NotAccepted,

    /// <summary>A real token past its <see cref="IraDataToken.ExpiresUtc"/>.</summary>
    Expired,

    /// <summary>The gateway is switched off (<see cref="DataGatewayOptions.Enabled"/>).</summary>
    Off,
}

/// <summary>
/// The tokens Ira's server reads the data gateway with: made and revoked by an admin, each the key it sends to
/// <c>GET api/data/…</c> (<see cref="Security.IraDataAuthentication"/>), and nowhere else.
/// </summary>
/// <remarks>
/// <para>
/// A token is <see cref="Prefix"/> and 32 random bytes in base64url (48 characters). Only its SHA-256 is stored: the
/// token is in the answer that made it and nowhere else, not in a table, a log line or the activity log. A token of 256
/// random bits needs no salt or slow hash: there is nothing to guess from its digest, and looking it up by its digest
/// leaks nothing about it through timing.
/// </para>
/// <para>
/// Each use reads the row again, so a revoke works at once, and reads its maker's account, so a token made by an admin
/// who was disabled or is no longer an admin opens nothing. Revoking that admin's sessions revokes his data tokens too
/// (<c>UserAdminService.RevokeSessionsAsync</c>). The last use is stamped at most once a minute, so a busy token is
/// not a write per call.
/// </para>
/// </remarks>
public sealed class IraDataTokens(
    TradingDbContext db,
    IOptionsMonitor<DataGatewayOptions> options,
    ILogger<IraDataTokens> logger,
    TimeProvider? time = null)
{
    /// <summary>
    /// Every data token starts with this. Not <c>ira_</c>, the phone token's prefix: neither scheme reads the other's
    /// tokens, and the console's JWT handler leaves both alone.
    /// </summary>
    public const string Prefix = "irad_";

    /// <summary>The token's length: the prefix and 32 bytes in unpadded base64url.</summary>
    public const int Length = 48;

    public const int MaxLabel = 60;

    /// <summary>The longest expiry an admin may set, in days.</summary>
    public const int MaxExpiryDays = 366;

    private static readonly TimeSpan StampEvery = TimeSpan.FromMinutes(1);

    private static readonly System.Buffers.SearchValues<char> Base64Url =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>A new token: <see cref="Prefix"/> and 32 bytes from the system's cryptographic generator.</summary>
    public static string NewSecret() =>
        Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>What is stored for a token: its SHA-256 as 64 lowercase hex digits.</summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Whether <paramref name="token"/> has a data token's shape (prefix, length, base64url), before any lookup.</summary>
    public static bool IsShape(string? token) =>
        token is { Length: Length }
        && token.StartsWith(Prefix, StringComparison.Ordinal)
        && token.AsSpan(Prefix.Length).IndexOfAnyExcept(Base64Url) < 0;

    /// <summary>
    /// The bearer of an Authorization header when it is a data token's (it starts with <see cref="Prefix"/>), whatever
    /// its shape; null for any other header, a console JWT or a phone token included.
    /// </summary>
    public static string? FromAuthorization(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        string value = header.Trim();
        if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        string bearer = value["Bearer ".Length..].Trim();
        return bearer.StartsWith(Prefix, StringComparison.Ordinal) ? bearer : null;
    }

    /// <summary>Every token not revoked (expired ones included, marked so), newest first.</summary>
    public async Task<IReadOnlyList<IraDataTokenView>> ListAsync(CancellationToken cancellationToken)
    {
        var now = Now();
        return (await db.IraDataTokens.AsNoTracking().Where(t => t.RevokedUtc == null).ToListAsync(cancellationToken))
            .OrderByDescending(t => t.CreatedUtc)
            .ThenByDescending(t => t.Id)
            .Select(t => View(t, now))
            .ToList();
    }

    /// <summary>
    /// Makes a token for a reader of the gateway (Ira's server, Muse), labelled as the admin says ("Ira server"),
    /// opening <paramref name="scopes"/> (all of them when null; <see cref="DataGatewayScopes"/>), working for
    /// <paramref name="expiresInDays"/> days or until revoked when that is null. Refused, with the reason, when the
    /// gateway is off, the label is missing or too long, a scope is unknown or none is given, the expiry is out of
    /// range, or the desk already holds <see cref="DataGatewayOptions.MaxTokens"/> working tokens.
    /// </summary>
    public async Task<(IraDataTokenMade? Made, string? Error)> CreateAsync(
        long userId, string userName, string? label, int? expiresInDays, IEnumerable<string?>? scopes, CancellationToken cancellationToken)
    {
        var o = options.CurrentValue;
        if (!o.Enabled) return (null, OffText);

        string name = (label ?? string.Empty).Trim();
        if (name.Length == 0) return (null, "Name the token, for example \"Ira server\".");
        if (name.Length > MaxLabel) return (null, $"A token's name is {MaxLabel} characters at most.");
        var (opens, scopeError) = DataGatewayScopes.Parse(scopes);
        if (opens is null) return (null, scopeError);
        if (expiresInDays is < 1 or > MaxExpiryDays) return (null, $"expiresInDays is 1 to {MaxExpiryDays}, or left out for a token that works until it is revoked.");

        var now = Now();
        int held = await db.IraDataTokens.CountAsync(t => t.RevokedUtc == null && (t.ExpiresUtc == null || t.ExpiresUtc > now), cancellationToken);
        int cap = Math.Max(1, o.MaxTokens);
        if (held >= cap) return (null, $"The desk already has {held} working data tokens, the most it allows (DataGateway:MaxTokens). Revoke one first.");

        string secret = NewSecret();
        var row = new IraDataToken
        {
            Label = name,
            TokenHash = Hash(secret),
            Scopes = DataGatewayScopes.Write(opens),
            CreatedByUserId = userId,
            CreatedByUserName = userName.Length > 100 ? userName[..100] : userName,
            CreatedUtc = now,
            ExpiresUtc = expiresInDays is int days ? now.AddDays(days) : null,
        };
        db.IraDataTokens.Add(row);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Ira data: {User} made data token #{Id} ({Label}), scopes {Scopes}, expires {Expires}",
            row.CreatedByUserName, row.Id, row.Label, row.Scopes, row.ExpiresUtc?.ToString("u") ?? "never");
        return (new IraDataTokenMade(View(row, now), secret), null);
    }

    /// <summary>Revokes a token, at once; null when there is no such token not already revoked.</summary>
    public async Task<IraDataTokenView?> RevokeAsync(long id, string byUserName, CancellationToken cancellationToken)
    {
        var row = await db.IraDataTokens.FirstOrDefaultAsync(t => t.Id == id && t.RevokedUtc == null, cancellationToken);
        if (row is null) return null;

        var now = Now();
        row.RevokedUtc = now;
        row.RevokedBy = byUserName.Length > 100 ? byUserName[..100] : byUserName;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Ira data: {User} revoked data token #{Id} ({Label})", row.RevokedBy, row.Id, row.Label);
        return View(row, now);
    }

    /// <summary>
    /// What a token opens as, or why it does not: the gateway off, not a token's shape, unknown, revoked, expired, or
    /// its maker no longer an active admin. A token that opens has its last use stamped, at most once a minute.
    /// </summary>
    public async Task<(IraDataCaller? Caller, IraDataRefusal Refusal)> AuthenticateAsync(string token, CancellationToken cancellationToken)
    {
        if (!options.CurrentValue.Enabled) return (null, IraDataRefusal.Off);
        if (!IsShape(token)) return (null, IraDataRefusal.NotAccepted);

        string hash = Hash(token);
        var row = await db.IraDataTokens.FirstOrDefaultAsync(t => t.TokenHash == hash && t.RevokedUtc == null, cancellationToken);
        if (row is null) return (null, IraDataRefusal.NotAccepted);

        var now = Now();
        if (row.ExpiresUtc is DateTime expires && expires <= now)
        {
            logger.LogInformation("Ira data: token #{Id} ({Label}) refused: it expired {Expires:u}", row.Id, row.Label, expires);
            return (null, IraDataRefusal.Expired);
        }

        bool makerIsAdmin = await db.AppUsers.AsNoTracking()
            .AnyAsync(u => u.Id == row.CreatedByUserId && u.IsActive && u.Role == UserRoles.Admin, cancellationToken);
        if (!makerIsAdmin)
        {
            logger.LogInformation("Ira data: token #{Id} ({Label}) refused: its maker {User} is not an active admin", row.Id, row.Label, row.CreatedByUserName);
            return (null, IraDataRefusal.NotAccepted);
        }

        if (row.LastUsedUtc is not DateTime used || now - used >= StampEvery)
        {
            row.LastUsedUtc = now;
            await db.SaveChangesAsync(cancellationToken);
        }

        return (new IraDataCaller(row.Id, row.Label, DataGatewayScopes.Read(row.Scopes)), IraDataRefusal.None);
    }

    public const string OffText = "The data gateway is switched off on this desk (DataGateway:Enabled).";

    private static IraDataTokenView View(IraDataToken t, DateTime now) => new(
        t.Id,
        t.Label,
        t.CreatedByUserName,
        Utc(t.CreatedUtc),
        t.ExpiresUtc is DateTime e ? Utc(e) : null,
        t.LastUsedUtc is DateTime u ? Utc(u) : null,
        t.RevokedUtc is DateTime r ? Utc(r) : null,
        t.RevokedBy,
        t.RevokedUtc is not null ? "revoked" : t.ExpiresUtc is DateTime x && x <= now ? "expired" : "active",
        DataGatewayScopes.Read(t.Scopes));

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
