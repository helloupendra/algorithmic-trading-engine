namespace AlgoTrading.Domain.Constants;

/// <summary>
/// The authorization roles recognised across the platform.
///
/// Stored as a plain string on <see cref="Entities.AppUser.Role"/> and emitted as a
/// <c>role</c> claim on the access token, so the same literals drive both
/// <c>[Authorize(Roles = ...)]</c> on the API and route guards in the web client.
/// </summary>
public static class UserRoles
{
    /// <summary>
    /// Full control: user management, instrument import, the global kill switch,
    /// and starting or stopping any strategy for any user.
    /// </summary>
    public const string Admin = "Admin";

    /// <summary>
    /// Standard trading account. Sees only its own simulation runs, orders,
    /// positions and P&amp;L, and may start or stop only its own strategies.
    /// </summary>
    public const string Trader = "Trader";

    /// <summary>
    /// A machine account — the Python engine's API user, and anything else that
    /// is not a person. It logs in and calls the API, but it is not a trader: it
    /// gets no capital, no module grants, and never appears in the traders list.
    /// Without this, a service account sitting in the Trader role is
    /// indistinguishable from a human with a trader's rights.
    /// </summary>
    public const string Service = "Service";

    /// <summary>
    /// A person who may look at the whole product and change nothing: the markets,
    /// the strategy library, stored backtests and research, mutual funds. The API
    /// refuses every write it makes except its own session's (Security/ViewOnly.cs),
    /// keeps it out of the admin pages, and gives it no runs, orders or broker
    /// account of its own. It reads the modules in
    /// <see cref="PlatformModules.ViewerReads"/> by role, without grants.
    /// </summary>
    public const string Viewer = "Viewer";

    /// <summary>What a view-only account is told when it asks to change something.</summary>
    public const string ViewOnlyMessage = "This is a view-only account.";

    /// <summary>
    /// Every role, for validation and for seeding the admin panel's role picker.
    /// </summary>
    public static readonly string[] All = { Admin, Trader, Viewer, Service };

    /// <summary>
    /// The roles an invite or an admin-made account may start with: people, never an
    /// admin (that is a change an admin makes to an account that already exists) and
    /// never the machine account.
    /// </summary>
    public static readonly string[] Invitable = { Trader, Viewer };

    /// <summary>
    /// Returns the canonical casing for <paramref name="role"/>, or null when it is
    /// not a recognised role. Comparison is case-insensitive so that input from the
    /// admin panel or a seed file does not have to match exactly.
    /// </summary>
    public static string? Normalize(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return null;
        }

        foreach (var known in All)
        {
            if (string.Equals(known, role.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        return null;
    }

    /// <summary>
    /// True when <paramref name="role"/> names a role the platform knows about.
    /// </summary>
    public static bool IsValid(string? role) => Normalize(role) is not null;
}
