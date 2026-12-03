using System.Net;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.Auth;
using AlgoTrading.Domain.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// Failed sign-ins counted per account: guessing one account's password from many addresses meets a limit, while the
/// desk's own programs on loopback are never refused.
/// </summary>
public class SignInThrottleTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private const string RightPassword = "the-right-password";

    /// <summary>An auth service that signs "admin" in with <see cref="RightPassword"/> and refuses anything else.</summary>
    private static IAuthService Auth(Action? onCall = null) => BrokerOAuthTests.Stub<IAuthService>.Create((name, args) =>
    {
        if (name != "LoginAsync") throw new NotSupportedException(name);
        onCall?.Invoke();
        var request = (LoginRequest)args![0]!;
        return request.Password == RightPassword
            ? Task.FromResult(new AuthResponse { User = new() { Id = 1, UserName = "admin", Role = UserRoles.Admin } })
            : Task.FromException<AuthResponse>(new InvalidOperationException("Invalid username/email or password."));
    });

    private static UserAuthController Controller(IAuthService auth, SignInThrottle throttle, string address)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        var states = new BrokerOAuthStates();
        return new UserAuthController(auth, states, throttle) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    private static Task<IActionResult> Login(UserAuthController controller, string name, string password) =>
        controller.Login(new LoginRequest { UserNameOrEmail = name, Password = password }, default);

    [Fact]
    public async Task Wrong_passwords_from_many_addresses_lock_the_account_name()
    {
        var throttle = new SignInThrottle(new Clock());
        int asked = 0;
        var auth = Auth(() => asked++);

        for (int i = 0; i < SignInThrottle.MaxFailures; i++)
            Assert.IsType<BadRequestObjectResult>(await Login(Controller(auth, throttle, $"203.0.113.{i + 1}"), "admin", "guess" + i));

        // A new address, even with the right password, now waits: the password is not even checked.
        var refused = await Login(Controller(auth, throttle, "198.51.100.7"), "Admin ", RightPassword);
        var status = Assert.IsType<ObjectResult>(refused);
        Assert.Equal(StatusCodes.Status429TooManyRequests, status.StatusCode);
        Assert.Equal(SignInThrottle.MaxFailures, asked);
    }

    [Fact]
    public async Task The_desk_on_loopback_is_neither_counted_nor_refused()
    {
        var throttle = new SignInThrottle(new Clock());
        var auth = Auth();

        for (int i = 0; i < SignInThrottle.MaxFailures; i++)
            await Login(Controller(auth, throttle, "203.0.113.9"), "admin", "guess" + i);

        Assert.IsType<OkObjectResult>(await Login(Controller(auth, throttle, "127.0.0.1"), "admin", RightPassword));
        Assert.IsType<OkObjectResult>(await Login(Controller(auth, throttle, "::1"), "admin", RightPassword));

        // Failures on loopback add nothing to the count.
        var fresh = new SignInThrottle(new Clock());
        for (int i = 0; i < SignInThrottle.MaxFailures * 2; i++)
            await Login(Controller(auth, fresh, "127.0.0.1"), "admin", "guess" + i);
        Assert.Null(fresh.RetryAfter("admin"));
    }

    [Fact]
    public async Task The_lock_lifts_once_the_window_has_passed()
    {
        var clock = new Clock();
        var throttle = new SignInThrottle(clock);
        var auth = Auth();

        for (int i = 0; i < SignInThrottle.MaxFailures; i++)
            await Login(Controller(auth, throttle, "203.0.113.9"), "admin", "guess" + i);
        Assert.NotNull(throttle.RetryAfter("admin"));

        clock.Now += SignInThrottle.Window;
        Assert.Null(throttle.RetryAfter("admin"));
        Assert.IsType<OkObjectResult>(await Login(Controller(auth, throttle, "203.0.113.9"), "admin", RightPassword));
    }

    [Fact]
    public async Task A_success_clears_the_count_and_other_names_are_untouched()
    {
        var throttle = new SignInThrottle(new Clock());
        var auth = Auth();

        for (int i = 0; i < SignInThrottle.MaxFailures - 1; i++)
            await Login(Controller(auth, throttle, "203.0.113.9"), "admin", "guess" + i);
        Assert.IsType<OkObjectResult>(await Login(Controller(auth, throttle, "203.0.113.9"), "admin", RightPassword));

        await Login(Controller(auth, throttle, "203.0.113.9"), "admin", "one-more-guess");
        Assert.Null(throttle.RetryAfter("admin"));

        for (int i = 0; i < SignInThrottle.MaxFailures; i++)
            throttle.Failed("someone-else");
        Assert.NotNull(throttle.RetryAfter("SOMEONE-ELSE"));
        Assert.Null(throttle.RetryAfter("admin"));
    }

    [Fact]
    public void A_spray_of_made_up_names_is_swept_once_it_expires()
    {
        var clock = new Clock();
        var throttle = new SignInThrottle(clock);
        for (int i = 0; i <= SignInThrottle.SweepAbove; i++)
            throttle.Failed("name-" + i);

        clock.Now += SignInThrottle.Window;
        throttle.Failed("one-more");
        Assert.Equal(1, throttle.Tracked);
    }
}
