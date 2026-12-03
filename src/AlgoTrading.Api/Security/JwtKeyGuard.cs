using System.Text;

namespace AlgoTrading.Api.Security;

/// <summary>
/// Refuses to start the API with a token-signing key that is missing, too short, or one of the placeholders the public
/// repository ships.
/// </summary>
/// <remarks>
/// Every console token is an HMAC-SHA256 signature with this key. The placeholders in <c>appsettings.json</c> and
/// <c>.env.example</c> are public, so a server that kept one would accept tokens signed by anyone who read them.
/// <c>scripts/setup.sh</c> writes a random key on first run; this is the check that one is in place. Development is
/// left alone, so a local run without a .env still starts.
/// </remarks>
public static class JwtKeyGuard
{
    /// <summary>The shortest key HMAC-SHA256 accepts: 32 bytes.</summary>
    public const int MinBytes = 32;

    /// <summary>How the placeholders this repository ships begin, compared ignoring case.</summary>
    public static readonly string[] PlaceholderPrefixes = ["REPLACE_", "REPLACE-", "YOUR_", "CHANGE_ME", "CHANGE-ME"];

    /// <summary>Why <paramref name="key"/> must not sign tokens; null when it may.</summary>
    public static string? Problem(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "Jwt:SecretKey is empty. Set JWT_SECRET_KEY in .env to a long random value.";
        string trimmed = key.Trim();
        if (PlaceholderPrefixes.Any(p => trimmed.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return "Jwt:SecretKey is still the placeholder from the repository, which anyone can read. Set JWT_SECRET_KEY in .env to a long random value.";
        if (Encoding.UTF8.GetByteCount(key) < MinBytes)
            return $"Jwt:SecretKey is shorter than {MinBytes} bytes. Set JWT_SECRET_KEY in .env to a long random value.";
        return null;
    }

    /// <summary>Throws when <paramref name="key"/> must not sign tokens, unless this is a Development run.</summary>
    public static void EnsureUsable(string? key, bool development)
    {
        if (development) return;
        if (Problem(key) is { } problem) throw new InvalidOperationException(problem);
    }
}
