using AlgoTrading.Api.Security;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>A production start refuses a token-signing key that is missing, short, or a public placeholder.</summary>
public class JwtKeyGuardTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("REPLACE_THIS_WITH_A_LONG_RANDOM_SECRET_KEY_AT_LEAST_32_CHARS")]
    [InlineData("REPLACE_WITH_A_RANDOM_STRING_OF_AT_LEAST_32_CHARACTERS")]
    [InlineData("your_jwt_secret_key_that_is_long_enough_123")]
    [InlineData("change-me-change-me-change-me-change-me-change-me")]
    [InlineData("short-but-random-9f8e7d")]
    public void A_missing_short_or_public_key_stops_a_production_start(string? key)
    {
        Assert.NotNull(JwtKeyGuard.Problem(key));
        Assert.Throws<InvalidOperationException>(() => JwtKeyGuard.EnsureUsable(key, development: false));
        JwtKeyGuard.EnsureUsable(key, development: true);
    }

    [Fact]
    public void The_placeholders_this_repository_ships_are_all_refused()
    {
        string root = FindRepoRoot();
        string appsettings = File.ReadAllText(Path.Combine(root, "src", "AlgoTrading.Api", "appsettings.json"));
        string committedKey = System.Text.Json.JsonDocument.Parse(appsettings).RootElement.GetProperty("Jwt").GetProperty("SecretKey").GetString()!;
        Assert.NotNull(JwtKeyGuard.Problem(committedKey));

        string example = File.ReadAllLines(Path.Combine(root, ".env.example"))
            .Single(line => line.StartsWith("JWT_SECRET_KEY=", StringComparison.Ordinal))["JWT_SECRET_KEY=".Length..];
        Assert.NotNull(JwtKeyGuard.Problem(example));
    }

    [Fact]
    public void A_random_key_passes()
    {
        string key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(36));
        Assert.Null(JwtKeyGuard.Problem(key));
        JwtKeyGuard.EnsureUsable(key, development: false);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlgoTrading.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
