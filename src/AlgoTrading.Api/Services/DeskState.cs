namespace AlgoTrading.Api.Services;

/// <summary>
/// Where the desk scripts keep their state (<c>DESK_STATE_DIR</c> in scripts/lib/desk-common.sh): the commit last
/// deployed, the Drive archive's manifest, the day's job markers.
/// </summary>
/// <remarks>
/// desk-common.sh sets <c>DESK_STATE_DIR</c> without exporting it, so the API the desk starts does not inherit it. The
/// API looks where the scripts put it for the user both run as: an exported <c>DESK_STATE_DIR</c> first (the archive
/// jobs export it), then <c>XDG_STATE_HOME</c>, <c>~/.local/state</c>, and a Mac's Application Support.
/// </remarks>
public static class DeskState
{
    /// <summary>The state directories to look in, most specific first; some may not exist.</summary>
    public static IReadOnlyList<string> Directories()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("DESK_STATE_DIR"),
            Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } xdg ? Path.Combine(xdg, "algotrading") : null,
            string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".local", "state", "algotrading"),
            OperatingSystem.IsMacOS() && !string.IsNullOrEmpty(home) ? Path.Combine(home, "Library", "Application Support", "algotrading") : null,
        };
        return candidates.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!).ToList();
    }

    /// <summary>The first <paramref name="fileName"/> that exists in <paramref name="directories"/>; null when none does.</summary>
    public static string? Find(string fileName, IEnumerable<string> directories) =>
        directories.Select(d => Path.Combine(d, fileName)).FirstOrDefault(File.Exists);
}
