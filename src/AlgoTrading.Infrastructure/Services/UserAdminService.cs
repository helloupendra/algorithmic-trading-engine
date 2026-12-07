using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.Users;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Services;

/// <summary>
/// Account administration and the module-grant check.
/// </summary>
public class UserAdminService : IUserAdminService
{
    /// <summary>
    /// The <c>system_settings</c> key prefix of a Telegram account linked to a console user (<c>ai.telegram.owner.&lt;id&gt;</c>,
    /// value the user name). Kept here so revoking an account's sessions can delete its links; the Telegram assistant
    /// reads the same constant.
    /// </summary>
    public const string TelegramOwnerPrefix = "ai.telegram.owner.";

    private readonly TradingDbContext _dbContext;
    private readonly PasswordHasher<AppUser> _passwordHasher;
    private readonly ITokenValidityService _tokenValidity;
    private readonly ILogger<UserAdminService> _logger;
    private readonly ILiveConnectionCloser? _liveConnections;

    /// <param name="liveConnections">The live feed's connections; the API has them, a worker does not.</param>
    public UserAdminService(
        TradingDbContext dbContext,
        PasswordHasher<AppUser> passwordHasher,
        ITokenValidityService tokenValidity,
        ILogger<UserAdminService> logger,
        ILiveConnectionCloser? liveConnections = null)
    {
        _dbContext = dbContext;
        _passwordHasher = passwordHasher;
        _tokenValidity = tokenValidity;
        _logger = logger;
        _liveConnections = liveConnections;
    }

    public async Task<IReadOnlyList<UserAdminResponse>> ListAsync(CancellationToken cancellationToken = default)
    {
        var users = await _dbContext.AppUsers
            .AsNoTracking()
            .Include(x => x.ModuleGrants)
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);

        var now = DateTime.UtcNow;

        var sessionCounts = await _dbContext.UserRefreshTokens
            .AsNoTracking()
            .Where(x => x.RevokedUtc == null && x.ExpiresUtc > now)
            .GroupBy(x => x.UserId)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.UserId, x => x.Count, cancellationToken);

        return users.Select(u => Map(u, sessionCounts.GetValueOrDefault(u.Id))).ToList();
    }

    public async Task<UserAdminResponse?> GetAsync(long userId, CancellationToken cancellationToken = default)
    {
        var user = await _dbContext.AppUsers
            .AsNoTracking()
            .Include(x => x.ModuleGrants)
            .Include(x => x.StrategyGrants)
            .Include(x => x.StrategyPackage)
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);

        if (user is null) return null;

        var now = DateTime.UtcNow;
        int sessions = await _dbContext.UserRefreshTokens
            .CountAsync(x => x.UserId == userId && x.RevokedUtc == null && x.ExpiresUtc > now, cancellationToken);

        return Map(user, sessions);
    }

    public async Task<UserAdminResponse> UpdateAsync(
        long userId,
        UpdateUserRequest request,
        long actingUserId,
        string actingUserName,
        CancellationToken cancellationToken = default)
    {
        await using var administration = await AccountAdministration.AcquireAsync(_dbContext, cancellationToken);
        var user = await _dbContext.AppUsers
            .Include(x => x.ModuleGrants)
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            ?? throw new InvalidOperationException($"No account with id {userId}.");

        await _dbContext.Entry(user).ReloadAsync(cancellationToken);
        string intendedRole = request.Role is null ? user.Role : UserRoles.Normalize(request.Role)
            ?? throw new InvalidOperationException($"'{request.Role}' is not a role.");
        await AccountAdministration.GuardAsync(_dbContext, user, intendedRole, request.IsActive ?? user.IsActive, cancellationToken);
        bool endSessions = false;

        if (request.Role is not null)
        {
            string role = UserRoles.Normalize(request.Role)
                ?? throw new InvalidOperationException(
                    $"'{request.Role}' is not a role. Expected one of: {string.Join(", ", UserRoles.All)}.");

            // Locking yourself out is not a decision anyone makes on purpose.
            if (userId == actingUserId && !string.Equals(role, UserRoles.Admin, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("You cannot remove your own admin role.");
            }


            // AdminOnly reads the role from the token, which is good for an hour.
            // Until 2 Nov a demoted admin kept the whole admin API for that hour,
            // promoting themselves back included. Only a real change: the same
            // role sent again signs nobody out.
            endSessions |= !string.Equals(user.Role, role, StringComparison.Ordinal);

            user.Role = role;
        }

        if (request.IsActive is not null)
        {
            if (userId == actingUserId && request.IsActive == false)
            {
                throw new InvalidOperationException("You cannot disable your own account.");
            }


            user.IsActive = request.IsActive.Value;

            // A disabled account must stop being signed in, not merely stop being
            // able to sign in again.
            endSessions |= !user.IsActive;
        }

        if (request.TotalCapital is not null)
        {
            if (request.TotalCapital < 0)
            {
                throw new InvalidOperationException("Capital cannot be negative.");
            }

            user.TotalCapital = request.TotalCapital.Value;
        }

        if (request.StrategyPackageId is not null)
        {
            // -1 means "no package", which means no strategies at all.
            long? packageId = request.StrategyPackageId.Value < 0 ? null : request.StrategyPackageId.Value;

            if (packageId is not null &&
                !await _dbContext.StrategyPackages.AnyAsync(x => x.Id == packageId, cancellationToken))
            {
                throw new InvalidOperationException($"No strategy package with id {packageId}.");
            }

            user.StrategyPackageId = packageId;
        }

        if (request.MaxConcurrentRuns is not null)
        {
            // -1 is the console's way of saying "clear the override".
            user.MaxConcurrentRuns = request.MaxConcurrentRuns.Value < 0
                ? null
                : request.MaxConcurrentRuns.Value;
        }

        user.UpdatedUtc = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);
        await administration.CommitAsync(cancellationToken);

        // After the save: it saves on the same context, so called earlier it wrote
        // half a request that a later check then refused.
        if (endSessions)
        {
            await RevokeSessionsAsync(userId, cancellationToken);
        }

        _logger.LogInformation("Account {UserName} updated by {Actor}.", user.UserName, actingUserName);

        return (await GetAsync(userId, cancellationToken))!;
    }

    public async Task<UserAdminResponse> SetGrantsAsync(
        long userId,
        IReadOnlyList<string> moduleKeys,
        string actingUserName,
        CancellationToken cancellationToken = default)
    {
        var user = await _dbContext.AppUsers
            .Include(x => x.ModuleGrants)
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            ?? throw new InvalidOperationException($"No account with id {userId}.");

        var wanted = moduleKeys
            .Select(k => k?.Trim().ToLowerInvariant() ?? string.Empty)
            .Where(k => k.Length > 0)
            .Distinct()
            .ToList();

        foreach (var key in wanted)
        {
            if (!PlatformModules.IsKnown(key))
            {
                throw new InvalidOperationException(
                    $"'{key}' is not a module. Expected one of: {string.Join(", ", PlatformModules.All.Select(m => m.Key))}.");
            }
        }

        var existing = user.ModuleGrants.ToList();

        foreach (var grant in existing.Where(g => !wanted.Contains(g.ModuleKey, StringComparer.OrdinalIgnoreCase)))
        {
            _dbContext.UserModuleGrants.Remove(grant);
        }

        var now = DateTime.UtcNow;

        foreach (var key in wanted.Where(k => !existing.Any(g => string.Equals(g.ModuleKey, k, StringComparison.OrdinalIgnoreCase))))
        {
            _dbContext.UserModuleGrants.Add(new UserModuleGrant
            {
                UserId = userId,
                ModuleKey = key,
                GrantedBy = actingUserName,
                GrantedUtc = now,
            });
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Grants for {UserName} set to [{Grants}] by {Actor}.",
            user.UserName, string.Join(", ", wanted), actingUserName);

        return (await GetAsync(userId, cancellationToken))!;
    }

    public async Task ResetPasswordAsync(
        long userId,
        string newPassword,
        string actingUserName,
        CancellationToken cancellationToken = default)
    {
        var user = await _dbContext.AppUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            ?? throw new InvalidOperationException($"No account with id {userId}.");

        user.PasswordHash = _passwordHasher.HashPassword(user, newPassword);
        user.UpdatedUtc = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync(cancellationToken);

        // Whoever held the old password must not keep a live session on it.
        await RevokeSessionsAsync(userId, cancellationToken);

        _logger.LogInformation("Password for {UserName} reset by {Actor}.", user.UserName, actingUserName);
    }

    public async Task ChangeOwnPasswordAsync(
        long userId,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        var user = await _dbContext.AppUsers.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            ?? throw new InvalidOperationException("Account not found.");

        var verified = _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword);

        if (verified == PasswordVerificationResult.Failed)
        {
            throw new InvalidOperationException("The current password is not correct.");
        }

        user.PasswordHash = _passwordHasher.HashPassword(user, newPassword);
        user.UpdatedUtc = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync(cancellationToken);

        // Refresh tokens rotate, so one stolen before the change would otherwise
        // outlive it indefinitely.
        await RevokeSessionsAsync(userId, cancellationToken);
    }

    public async Task<int> RevokeSessionsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;

        int liveCount = await _dbContext.UserRefreshTokens
            .CountAsync(x => x.UserId == userId && x.RevokedUtc == null && x.ExpiresUtc > now, cancellationToken);

        // The cutoff, login sessions and refresh credentials change together
        // under the same user row lock as refresh rotation.
        await _tokenValidity.InvalidateExistingTokensAsync(userId, cancellationToken);

        // "Every session signed out" has to cover the account's other ways in (24 Nov 2026 review): Ira phone tokens
        // never expire and were checked against nothing else, and a linked Telegram chat kept getting desk-wide
        // answers and alerts. Both are cut here, so a password change, a reset, a role change or disabling the account
        // ends them too; the owner pairs the phone and Telegram again after.
        await RevokeLinkedAccessAsync(userId, now, cancellationToken);

        _liveConnections?.CloseConnectionsOf(userId);

        return liveCount;
    }

    private async Task RevokeLinkedAccessAsync(long userId, DateTime now, CancellationToken cancellationToken)
    {
        var phones = await _dbContext.AiPhoneTokens
            .Where(t => t.UserId == userId && t.RevokedUtc == null)
            .ToListAsync(cancellationToken);
        foreach (var phone in phones) phone.RevokedUtc = now;

        // The data gateway's tokens this account made: a password reset is often the answer to a stolen session, and a
        // stolen admin session could have made one.
        var dataTokens = await _dbContext.IraDataTokens
            .Where(t => t.CreatedByUserId == userId && t.RevokedUtc == null)
            .ToListAsync(cancellationToken);
        foreach (var token in dataTokens)
        {
            token.RevokedUtc = now;
            token.RevokedBy = "sessions revoked";
        }

        string? userName = await _dbContext.AppUsers
            .Where(u => u.Id == userId)
            .Select(u => u.UserName)
            .FirstOrDefaultAsync(cancellationToken);
        var links = userName is null
            ? []
            : await _dbContext.SystemSettings
                .Where(s => s.Key.StartsWith(TelegramOwnerPrefix) && s.Value == userName)
                .ToListAsync(cancellationToken);
        _dbContext.SystemSettings.RemoveRange(links);

        if (phones.Count > 0 || dataTokens.Count > 0 || links.Count > 0)
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Revoked {Phones} Ira phone token(s), {DataTokens} Ira data token(s) and {Links} Telegram link(s) of user {UserId} with its sessions.",
                phones.Count, dataTokens.Count, links.Count, userId);
        }
    }

    public async Task<bool> IsModuleAllowedAsync(
        long userId,
        string moduleKey,
        CancellationToken cancellationToken = default)
    {
        var user = await _dbContext.AppUsers
            .AsNoTracking()
            .Where(x => x.Id == userId)
            .Select(x => new { x.Role, x.IsActive })
            .FirstOrDefaultAsync(cancellationToken);

        if (user is null || !user.IsActive) return false;

        // Admins have every module by definition. A Service account is the
        // platform's own machine user — the Python engine — provisioned by the
        // operator; it is not a person and has no grants to hold. It still cannot
        // reach anything behind the AdminOnly policy.
        if (string.Equals(user.Role, UserRoles.Admin, StringComparison.Ordinal) ||
            string.Equals(user.Role, UserRoles.Service, StringComparison.Ordinal))
        {
            return true;
        }

        // A view-only account reads a fixed set by its role, whatever grants a row may hold; that it may only read
        // is the API's ViewOnlyGuard and the module gate's own check.
        if (string.Equals(user.Role, UserRoles.Viewer, StringComparison.Ordinal))
        {
            return PlatformModules.ViewerReads.Contains(moduleKey, StringComparer.Ordinal);
        }

        return await _dbContext.UserModuleGrants
            .AsNoTracking()
            .AnyAsync(x => x.UserId == userId && x.ModuleKey == moduleKey, cancellationToken);
    }

    private static UserAdminResponse Map(AppUser user, int sessions) => new()
    {
        Id = user.Id,
        UserName = user.UserName,
        Email = user.Email,
        Role = user.Role,
        IsActive = user.IsActive,
        TotalCapital = user.TotalCapital,
        MaxConcurrentRuns = user.MaxConcurrentRuns,
        ModuleGrants = user.ModuleGrants.Select(g => g.ModuleKey).OrderBy(x => x).ToList(),
        StrategyPackageId = user.StrategyPackageId,
        StrategyPackageName = user.StrategyPackage?.Name,
        StrategyGrants = user.StrategyGrants.Select(g => g.StrategyName).OrderBy(x => x).ToList(),
        ActiveSessions = sessions,
        CreatedUtc = user.CreatedUtc,
        LastLoginUtc = user.LastLoginUtc,
    };
}
