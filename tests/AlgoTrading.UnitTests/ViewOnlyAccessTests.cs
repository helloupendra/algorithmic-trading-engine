using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Hubs;
using AlgoTrading.Api.Security;
using AlgoTrading.Application.Configuration;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.Auth;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// A view-only account (the Viewer role) reads the product and changes nothing, and the API, not the console, is
/// what makes that true.
/// </summary>
/// <remarks>
/// The walk sends every endpoint the API maps a Viewer's request, through the API's own policies and
/// <see cref="ViewOnlyGuard"/>, and stops it just before the endpoint would run. An endpoint added tomorrow is in the
/// walk without anyone adding it: if it writes, a Viewer must be refused it, and if a Viewer is not, this fails.
/// </remarks>
public class ViewOnlyAccessTests
{
    private const long AdminId = 1;
    private const long ServiceId = 5;
    private const long TraderId = 8;
    private const long ViewerId = 9;

    /// <summary>What the stand-in for every endpoint answers: the request passed every check and would have run.</summary>
    private const HttpStatusCode Reached = (HttpStatusCode)299;

    private const string EndpointHeader = "X-Matched-Endpoint";

    /// <summary>Everything a Viewer may change: its own session. Adding to it is a decision, made here.</summary>
    private static readonly string[] OwnSessionWrites =
    [
        "InvitesController.Accept",
        "OwnPasswordController.Change",
        "UserAuthController.Login",
        "UserAuthController.Logout",
        "UserAuthController.Refresh",
    ];

    /// <summary>
    /// GETs a Viewer is refused: each changes something when read (a write, a feed subscription, a stored mark, a dead
    /// process's id cleared) or reads the desk's own machinery (broker session, feed processes, the kill switch's who
    /// and why, the server's paths) or what the owner trades with real money.
    /// </summary>
    private static readonly string[] RefusedReads =
    [
        "AlertsController.GetStatus",
        "AuthController.GetSession",
        "BacktestController.GetLogs",
        "InstrumentsController.GetMasters",
        "LevelAlertsController.GetStatus",
        "LiveDataController.GetAllStatuses",
        "LiveDataController.GetStaleWatchlist",
        "LiveDataController.GetStatus",
        "LiveDataController.GetWatchlist",
        "LiveSummaryController.Get",
        "ManualOrdersController.GetInstrument",
        "OptionChainController.GetHealth",
        "OptionChainController.GetPollerStatus",
        "RiskController.GetKillSwitchStatus",
        "RiskController.GetKillSwitchStatusOld",
        "SimulatorController.GetPaperPositions",
        "StrategyController.GetLive",
        "StrategyController.GetRunLive",
    ];

    /// <summary>Policies that admit no Viewer: the admin's, and the machine credentials' own schemes.</summary>
    private static readonly string[] PoliciesClosedToViewers =
    [
        AuthorizationPolicies.AdminOnly,
        AuthorizationPolicies.IraPhone,
        AuthorizationPolicies.IraData,
        AuthorizationPolicies.MetricsScrape,
    ];

    // ------------------------------------------------------------------ the walk

    [Fact]
    public async Task A_viewer_is_refused_every_write_but_its_own_session_and_every_endpoint_closed_to_it()
    {
        await using var gate = await Gate.StartAsync();
        var failures = new List<string>();
        int writes = 0, adminOnly = 0, readable = 0;

        foreach (var endpoint in gate.Endpoints.Where(e => e.Metadata.GetMetadata<HubMetadata>() is null))
        {
            string url = UrlFor(endpoint.RoutePattern);
            string name = NameOf(endpoint);

            foreach (string method in MethodsOf(endpoint))
            {
                using var response = await gate.SendAsync(method, url, ViewerId);
                string matched = response.Headers.TryGetValues(EndpointHeader, out var values) ? values.Single() : "(none)";
                if (matched != endpoint.DisplayName)
                {
                    failures.Add($"{method} {url} reached {matched}, not {endpoint.DisplayName}: pick a sample value that routes to it");
                    continue;
                }

                bool refused = response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized;
                bool expectRefused = ClosedToViewers(endpoint, method, name);
                if (expectRefused && !refused)
                    failures.Add($"{method} {url} ({name}) answered a Viewer {(int)response.StatusCode}; it must be refused");
                if (!expectRefused && response.StatusCode != Reached)
                    failures.Add($"{method} {url} ({name}) refused a Viewer ({(int)response.StatusCode}), which may read it");

                if (!ViewOnly.IsRead(method)) writes++;
                if (HasPolicy(endpoint, AuthorizationPolicies.AdminOnly)) adminOnly++;
                if (!expectRefused) readable++;
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        // The walk saw the API, not an empty host.
        Assert.True(writes > 150, $"only {writes} writes were walked");
        Assert.True(adminOnly > 100, $"only {adminOnly} admin-only requests were walked");
        Assert.True(readable > 50, $"only {readable} reads were open to a Viewer");
    }

    [Fact]
    public void The_writes_a_viewer_may_make_are_its_own_session_and_nothing_else()
    {
        var marked = ActionsCarrying<ViewerMayCallAttribute>();
        Assert.Equal(OwnSessionWrites, marked);
    }

    [Fact]
    public void The_reads_refused_to_a_viewer_are_the_ones_named_here()
    {
        var marked = ActionsCarrying<ViewerRefusedAttribute>();
        Assert.Equal(RefusedReads, marked);
    }

    [Fact]
    public async Task The_viewer_s_own_session_endpoints_reach_their_actions()
    {
        await using var gate = await Gate.StartAsync();

        foreach (string name in OwnSessionWrites)
        {
            var endpoint = gate.Endpoints.Single(e => NameOf(e) == name);
            using var response = await gate.SendAsync("POST", UrlFor(endpoint.RoutePattern), ViewerId);
            Assert.True(response.StatusCode == Reached, $"{name} answered a Viewer {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task A_refused_write_says_plainly_that_the_account_is_view_only()
    {
        await using var gate = await Gate.StartAsync();

        // A trader's own watchlist: open to any signed-in person with the grant, so only the view-only rule stops it.
        using var response = await gate.SendAsync("POST", "/api/Watchlist/me", ViewerId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(UserRoles.ViewOnlyMessage, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var trader = await gate.SendAsync("POST", "/api/Watchlist/me", TraderId);
        Assert.Equal(Reached, trader.StatusCode);
    }

    public static TheoryData<string> RefusedReadNames => new(RefusedReads);

    [Theory]
    [MemberData(nameof(RefusedReadNames))]
    public async Task A_get_with_a_side_effect_or_the_desks_machinery_is_refused_to_a_viewer_only(string name)
    {
        await using var gate = await Gate.StartAsync();
        var endpoint = gate.Endpoints.Single(e => NameOf(e) == name);
        string url = UrlFor(endpoint.RoutePattern);

        using var viewer = await gate.SendAsync("GET", url, ViewerId);
        Assert.Equal(HttpStatusCode.Forbidden, viewer.StatusCode);
        Assert.Contains(UserRoles.ViewOnlyMessage, await viewer.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Nobody else is touched by the view-only rule.
        using var trader = await gate.SendAsync("GET", url, TraderId);
        Assert.Equal(Reached, trader.StatusCode);
    }

    [Fact]
    public async Task The_machine_credentials_schemes_do_not_take_a_viewer_s_session()
    {
        await using var gate = await Gate.StartAsync();

        // The data gateway, the phone's ask and the metrics scrape, each by the method it answers.
        foreach (var (method, path) in new[] { ("GET", "/api/data/catalog"), ("POST", "/api/Ira/ask"), ("GET", "/metrics") })
        {
            using var response = await gate.SendAsync(method, path, ViewerId);
            string matched = response.Headers.TryGetValues(EndpointHeader, out var values) ? values.Single() : "(none)";
            Assert.NotEqual("(none)", matched);
            Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                $"{method} {path} ({matched}) answered a Viewer {(int)response.StatusCode}");
        }
    }

    // ------------------------------------------------------------------ the live feed hub

    [Fact]
    public async Task A_viewer_still_connects_to_the_live_feed()
    {
        await using var gate = await Gate.StartAsync();

        // The handshake is a POST; what a Viewer may do over the connection is the hub filter's to decide.
        using var response = await gate.SendAsync("POST", $"{LiveFeedHubSetup.Path}/negotiate?negotiateVersion=1", ViewerId);

        Assert.Equal(Reached, response.StatusCode);
    }

    [Fact]
    public void On_the_hub_a_viewer_may_only_shape_what_its_own_connection_is_sent()
    {
        var allowed = typeof(LiveFeedHub).Assembly.GetTypes()
            .Where(t => typeof(Hub).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => HubMethods(t).Select(m => (Hub: t, Method: m)))
            .Where(x => x.Method.GetCustomAttribute<ViewerMayCallAttribute>() is not null)
            .Select(x => $"{x.Hub.Name}.{x.Method.Name}")
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ["LiveFeedHub.Subscribe", "LiveFeedHub.SubscribeAll", "LiveFeedHub.Unsubscribe", "LiveFeedHub.UnsubscribeAll"],
            allowed);
    }

    [Fact]
    public async Task The_hub_filter_refuses_a_viewer_any_method_not_marked_for_it()
    {
        var filter = new ViewOnlyHubFilter();
        var marked = typeof(LiveFeedHub).GetMethod(nameof(LiveFeedHub.Subscribe))!;
        var unmarked = typeof(HubWithAWrite).GetMethod(nameof(HubWithAWrite.Flatten))!;

        Assert.Equal("ran", await filter.InvokeMethodAsync(Invocation(ViewerId, marked), _ => ValueTask.FromResult<object?>("ran")));
        var refused = await Assert.ThrowsAsync<HubException>(async () =>
            await filter.InvokeMethodAsync(Invocation(ViewerId, unmarked), _ => ValueTask.FromResult<object?>("ran")));
        Assert.Equal(UserRoles.ViewOnlyMessage, refused.Message);

        // A trader and an admin are not the filter's business.
        Assert.Equal("ran", await filter.InvokeMethodAsync(Invocation(TraderId, unmarked), _ => ValueTask.FromResult<object?>("ran")));
        Assert.Equal("ran", await filter.InvokeMethodAsync(Invocation(AdminId, unmarked), _ => ValueTask.FromResult<object?>("ran")));
    }

    // ------------------------------------------------------------------ module grants

    [Fact]
    public async Task A_viewer_reads_its_modules_by_role_and_never_the_notebook()
    {
        await using var db = Db();
        db.AppUsers.AddRange(
            new AppUser { Id = ViewerId, UserName = "viewer", Email = "v@example.com", Role = UserRoles.Viewer, IsActive = true },
            new AppUser { Id = 10, UserName = "gone", Email = "g@example.com", Role = UserRoles.Viewer, IsActive = false });
        // A grant row on a Viewer changes nothing: its modules are its role's.
        db.UserModuleGrants.Add(new UserModuleGrant { UserId = ViewerId, ModuleKey = PlatformModules.Notebook });
        await db.SaveChangesAsync();
        var users = new UserAdminService(db, new PasswordHasher<AppUser>(), RecordingFake<ITokenValidityService>.Create(new ConcurrentQueue<string>()),
            NullLogger<UserAdminService>.Instance);

        foreach (string module in PlatformModules.ViewerReads)
            Assert.True(await users.IsModuleAllowedAsync(ViewerId, module), module);
        Assert.False(await users.IsModuleAllowedAsync(ViewerId, PlatformModules.Notebook));
        Assert.False(await users.IsModuleAllowedAsync(10, PlatformModules.MarketData));

        var me = await new AuthService(db, new PasswordHasher<AppUser>(), Options.Create(new JwtOptions())).GetMeAsync(ViewerId);
        Assert.Equal(PlatformModules.ViewerReads, me!.ModuleGrants);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task The_module_gate_lets_a_viewer_read_and_refuses_its_writes_on_its_own(string method)
    {
        var gateAttribute = new RequireModuleAttribute(PlatformModules.MarketData);

        var write = ModuleContext(method, ViewerId);
        await gateAttribute.OnAuthorizationAsync(write);
        var refused = Assert.IsType<ObjectResult>(write.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);

        var read = ModuleContext("GET", ViewerId);
        await gateAttribute.OnAuthorizationAsync(read);
        Assert.Null(read.Result);

        var traderWrite = ModuleContext(method, TraderId);
        await gateAttribute.OnAuthorizationAsync(traderWrite);
        Assert.Null(traderWrite.Result);
    }

    [Fact]
    public async Task A_viewer_sees_the_whole_strategy_library_and_can_deploy_none_of_it()
    {
        await using var db = Db();
        db.AppUsers.Add(new AppUser { Id = ViewerId, UserName = "viewer", Email = "v@example.com", Role = UserRoles.Viewer, IsActive = true });
        await db.SaveChangesAsync();
        var access = new StrategyAccessService(db, RecordingFake<IRiskLimitsStore>.Create(new ConcurrentQueue<string>()));

        var mine = await access.GetAccessAsync(ViewerId);
        Assert.True(mine.AllowsStrategy("ORB"));
        Assert.True(mine.IsViewOnly);
        Assert.False(mine.IsUnrestricted);

        var decision = await access.CanDeployAsync(ViewerId, "ORB", "NIFTY", 1, "LivePaper", 0);
        Assert.False(decision.Allowed);
        Assert.Equal(UserRoles.ViewOnlyMessage, decision.Reason);
    }

    // ------------------------------------------------------------------ invites

    [Fact]
    public async Task An_admin_can_invite_a_viewer_who_signs_in_as_one()
    {
        await using var db = Db();
        var auth = Auth(db);
        var invites = Invites(db, auth);

        var created = Assert.IsType<OkObjectResult>(await invites.Create(
            new InvitesController.CreateInviteRequest("Friend@Example.com", "friend", null, null, null, "viewer"),
            new ConfigurationBuilder().Build(), default));
        string link = (string)created.Value!.GetType().GetProperty("Link")!.GetValue(created.Value)!;
        Assert.Equal(UserRoles.Viewer, (await db.UserInvites.SingleAsync()).Role);

        var accepted = Assert.IsType<OkObjectResult>(await invites.Accept(
            link[(link.LastIndexOf('/') + 1)..], new InvitesController.AcceptInviteRequest("friend", "their-own-password"), default));

        var account = await db.AppUsers.SingleAsync(x => x.UserName == "friend");
        Assert.Equal(UserRoles.Viewer, account.Role);
        Assert.Empty(await db.UserModuleGrants.Where(x => x.UserId == account.Id).ToListAsync());
        // The token handed back at acceptance already carries the role: never a trader's token for an hour.
        var token = new JwtSecurityTokenHandler().ReadJwtToken(((AuthResponse)accepted.Value!).AccessToken);
        var roles = token.Claims.Where(c => c.Type == "role").Select(c => c.Value).Distinct().ToList();
        Assert.Equal([UserRoles.Viewer], roles);
    }

    [Fact]
    public async Task An_invite_without_a_role_is_still_a_trader_s()
    {
        await using var db = Db();
        var invites = Invites(db, Auth(db));

        Assert.IsType<OkObjectResult>(await invites.Create(
            new InvitesController.CreateInviteRequest("t@example.com", null, [PlatformModules.MarketData], null, null),
            new ConfigurationBuilder().Build(), default));

        Assert.Equal(UserRoles.Trader, (await db.UserInvites.SingleAsync()).Role);
    }

    [Theory]
    [InlineData("Admin", null)]
    [InlineData("Service", null)]
    [InlineData("Owner", null)]
    [InlineData("Viewer", PlatformModules.MarketData)]
    public async Task An_invite_cannot_make_an_admin_or_promise_a_viewer_grants(string role, string? module)
    {
        await using var db = Db();
        var invites = Invites(db, Auth(db));

        var answer = await invites.Create(
            new InvitesController.CreateInviteRequest("x@example.com", null, module is null ? null : [module], null, null, role),
            new ConfigurationBuilder().Build(), default);

        Assert.IsType<BadRequestObjectResult>(answer);
        Assert.Empty(await db.UserInvites.ToListAsync());
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Service")]
    public async Task An_account_is_never_created_as_an_admin_or_the_machine(string role)
    {
        await using var db = Db();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Auth(db).RegisterAsync(
            new RegisterRequest { UserName = "someone", Email = "s@example.com", Password = "password-1", Role = role }));
        Assert.Empty(await db.AppUsers.ToListAsync());
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>What a Viewer must be refused, read off the endpoint itself rather than the guard's code.</summary>
    private static bool ClosedToViewers(RouteEndpoint endpoint, string method, string name)
    {
        if (!ViewOnly.IsRead(method)) return !OwnSessionWrites.Contains(name);
        if (RefusedReads.Contains(name)) return true;
        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null) return false;

        foreach (var data in endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>())
        {
            if (data.Policy is not null && PoliciesClosedToViewers.Contains(data.Policy)) return true;
            if (data.Roles is { } roles && !roles.Split(',').Select(r => r.Trim()).Contains(UserRoles.Viewer)) return true;
        }

        return false;
    }

    private static bool HasPolicy(Endpoint endpoint, string policy)
        => endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(d => d.Policy == policy)
           && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null;

    private static string NameOf(Endpoint endpoint)
        => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action
            ? $"{action.ControllerTypeInfo.Name}.{action.MethodInfo.Name}"
            : endpoint.DisplayName ?? "(unnamed)";

    private static IEnumerable<string> MethodsOf(Endpoint endpoint)
        => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods ? methods : ["GET", "POST"];

    private static string[] ActionsCarrying<TAttribute>() where TAttribute : Attribute
        => typeof(UserAuthController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<TAttribute>() is not null)
                .Select(m => $"{t.Name}.{m.Name}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static IEnumerable<MethodInfo> HubMethods(Type hub)
        => hub.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetBaseDefinition().DeclaringType == hub);

    /// <summary>A URL that routes to <paramref name="pattern"/>: each parameter filled with a value its constraints accept.</summary>
    private static string UrlFor(RoutePattern pattern)
        => "/" + string.Join("/", pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart parameter => SampleFor(parameter),
            _ => throw new InvalidOperationException($"A route part this walk cannot fill, in {pattern.RawText}."),
        }))));

    private static string SampleFor(RoutePatternParameterPart parameter)
    {
        var constraints = parameter.ParameterPolicies.Select(p => p.Content ?? string.Empty).ToList();
        if (constraints.Any(c => c is "int" or "long" || c.StartsWith("min(", StringComparison.Ordinal) || c.StartsWith("range(", StringComparison.Ordinal)))
            return "7";
        if (constraints.Contains("guid")) return "0f8fad5b-d9cb-469f-a165-70867728950e";
        if (constraints.Contains("datetime")) return "2026-01-02";
        if (constraints.Contains("bool")) return "true";
        if (constraints.Any(c => c is "decimal" or "double" or "float")) return "1.5";
        if (constraints.Contains("alpha")) return "sample";
        return "sample7";
    }

    private static TradingDbContext Db()
        => new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"viewer-{Guid.NewGuid():N}").Options);

    private static AuthService Auth(TradingDbContext db)
        => new(db, new PasswordHasher<AppUser>(), Options.Create(new JwtOptions
        {
            SecretKey = new string('k', 64), Issuer = "i", Audience = "a", AccessTokenMinutes = 60, RefreshTokenDays = 7,
        }));

    private static InvitesController Invites(TradingDbContext db, IAuthService auth)
    {
        var users = new UserAdminService(db, new PasswordHasher<AppUser>(), RecordingFake<ITokenValidityService>.Create(new ConcurrentQueue<string>()),
            NullLogger<UserAdminService>.Instance);
        return new InvitesController(db, auth, users, NullLogger<InvitesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(AdminId) } },
        };
    }

    private static ClaimsPrincipal Principal(long userId)
    {
        string role = userId switch
        {
            AdminId => UserRoles.Admin,
            ServiceId => UserRoles.Service,
            ViewerId => UserRoles.Viewer,
            _ => UserRoles.Trader,
        };
        return new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Name, $"user{userId}"),
                new Claim(ClaimTypes.Role, role),
            ],
            RoleHeader.SchemeName));
    }

    private static AuthorizationFilterContext ModuleContext(string method, long userId)
    {
        var services = new ServiceCollection().AddSingleton(EveryModuleGranted.Create()).BuildServiceProvider();
        var http = new DefaultHttpContext { User = Principal(userId), RequestServices = services };
        http.Request.Method = method;
        return new AuthorizationFilterContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>());
    }

    private static HubInvocationContext Invocation(long userId, MethodInfo method)
        => new(new Caller(Principal(userId)), new ServiceCollection().BuildServiceProvider(),
            (Hub)RuntimeHelpers.GetUninitializedObject(method.DeclaringType!), method, []);

    /// <summary>A hub method nobody marked: what a Viewer must be refused when one is added.</summary>
    private sealed class HubWithAWrite : Hub
    {
        public Task Flatten() => Task.CompletedTask;
    }

    private sealed class Caller(ClaimsPrincipal user) : HubCallerContext
    {
        public override string ConnectionId => "test-connection";
        public override string? UserIdentifier => user.FindFirstValue(ClaimTypes.NameIdentifier);
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    /// <summary>
    /// Every controller of the API and the live feed hub, behind the API's own policies, schemes and view-only guard,
    /// with a stand-in that answers <see cref="Reached"/> where the endpoint would have run.
    /// </summary>
    private sealed class Gate : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private Gate(WebApplication app)
        {
            _app = app;
            _client = app.GetTestClient();
            Endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        }

        public IReadOnlyList<RouteEndpoint> Endpoints { get; }

        public static async Task<Gate> StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddControllers().ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new AssemblyPart(typeof(UserAuthController).Assembly));
            });
            builder.Services.AddSignalR();
            builder.Services.AddAuthentication(RoleHeader.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, RoleHeader>(RoleHeader.SchemeName, null)
                .AddIraPhoneTokens()
                .AddIraDataTokens()
                .AddMetricsScraping(builder.Configuration);
            builder.Services.AddAuthorizationBuilder().AddPlatformPolicies();

            var app = builder.Build();
            app.UseRouting();
            app.Use((context, next) =>
            {
                context.Response.Headers[EndpointHeader] = context.GetEndpoint()?.DisplayName ?? "(none)";
                return next(context);
            });
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseViewOnlyGuard();
            // Past every check. The endpoint is not run: here it has none of its services.
            app.Use((HttpContext context, RequestDelegate _) =>
            {
                context.Response.StatusCode = (int)Reached;
                return Task.CompletedTask;
            });
            app.MapControllers();
            app.MapLiveFeedHub();
            app.MapScrapeEndpoint();
            await app.StartAsync();
            return new Gate(app);
        }

        public async Task<HttpResponseMessage> SendAsync(string method, string path, long userId)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.Add(RoleHeader.UserHeader, userId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // The Viewer's own console session, as it would arrive: not a phone, data or scrape credential.
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "a-console-session-token");
            if (!ViewOnly.IsRead(method)) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            return await _client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    /// <summary>Signs a request in as X-Test-User with its account's role: 1 Admin, 5 Service, 9 Viewer, anyone else Trader.</summary>
    private sealed class RoleHeader(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";
        public const string UserHeader = "X-Test-User";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserHeader, out var value) || !long.TryParse(value, out var userId))
                return Task.FromResult(AuthenticateResult.NoResult());

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(Principal(userId), SchemeName)));
        }
    }
}
