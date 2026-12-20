namespace AlgoTrading.Domain.Entities;

/// <summary>
/// The credential Ira's server reads the desk's data with (4 Dec 2026): what it sends as <c>Authorization: Bearer
/// irad_…</c> to the read-only data gateway under <c>GET api/data/…</c>, and nowhere else. An admin makes one on the
/// console's API, sees it once, and may revoke it at any time.
/// </summary>
/// <remarks>
/// Only the SHA-256 of the token is kept (<see cref="TokenHash"/>), never the token: a copy of the table opens nothing.
/// A revoked or expired token keeps its row, so the list can say when and by whom; it is refused from that moment.
/// Unlike <see cref="AiPhoneToken"/> it does not ask as a person: the requests it opens are reads of market data and
/// of the desk's paper runs, never a user record, a secret, or anything that writes.
/// </remarks>
public class IraDataToken
{
    public long Id { get; set; }

    /// <summary>What the admin called it ("Ira server, GCP").</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>The token's SHA-256, as 64 lowercase hex digits. Unique.</summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// What it may read, comma-separated: <c>desk</c>, <c>market</c>, <c>server</c> (<c>DataGatewayScopes</c>). Empty
    /// opens nothing but the catalog. Tokens made before scopes (20 Dec 2026) were given all three.
    /// </summary>
    public string Scopes { get; set; } = string.Empty;

    /// <summary>The admin who made it. The token works only while that account is an active admin.</summary>
    public long CreatedByUserId { get; set; }

    public string CreatedByUserName { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }

    /// <summary>When it stops working by itself; null when it works until revoked.</summary>
    public DateTime? ExpiresUtc { get; set; }

    /// <summary>When it last opened the gateway, stamped at most once a minute; null until it is first used.</summary>
    public DateTime? LastUsedUtc { get; set; }

    /// <summary>When it was revoked; null while it works.</summary>
    public DateTime? RevokedUtc { get; set; }

    /// <summary>Who revoked it: an admin's user name, or the reason (its maker's sessions were revoked).</summary>
    public string? RevokedBy { get; set; }
}
