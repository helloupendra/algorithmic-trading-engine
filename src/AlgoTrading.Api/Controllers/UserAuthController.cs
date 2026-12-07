
using System.Security.Claims;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.IdentityModel.Tokens.Jwt;
using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services;

namespace AlgoTrading.Api.Controllers
{

    [ApiController]
    [Route("api/[controller]")]
    public class UserAuthController : ControllerBase
    {

        private readonly IAuthService _authService;
        private readonly BrokerOAuthStates _brokerStates;
        private readonly SignInThrottle _throttle;

        public UserAuthController(IAuthService authService, BrokerOAuthStates brokerStates, SignInThrottle throttle)
        {
            _authService = authService;
            _brokerStates = brokerStates;
            _throttle = throttle;
        }

        [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
        [HttpPost("register")]
        public async Task<IActionResult> Register(
            [FromBody] RegisterRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var result = await _authService.RegisterAsync(request, cancellationToken);

                HttpContext.Describe(
                    $"Created the account {result.User.UserName} ({result.User.Role}).",
                    "user",
                    result.User.Id.ToString());

                return Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        /// <summary>
        /// Anonymous by necessity: this is where a caller obtains the token that
        /// every other endpoint requires. Failures are recorded to the activity
        /// log with the attempted username, which is not a secret; the password
        /// is never touched.
        /// </summary>
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitPolicies.SignIn)]
        [HttpPost("login")]
        [ViewerMayCall("Signing in.")]
        public async Task<IActionResult> Login(
            [FromBody] LoginRequest request,
            CancellationToken cancellationToken)
        {
            // A sign-in carries no token yet, so the activity log cannot name the
            // caller from the request itself. Both outcomes name them here: who
            // got in, and — the row that matters more — which name was tried and
            // refused. The submitted username is not a secret; the password is
            // never touched.
            string attempted = request.UserNameOrEmail?.Trim() ?? string.Empty;

            // Counted per name as well as per address: see SignInThrottle. The desk's own programs sign in on
            // loopback and are left out, so nobody can stop them by failing the admin's sign-in on purpose.
            bool counted = SignInThrottle.Applies(HttpContext.Connection.RemoteIpAddress);
            if (counted && _throttle.RetryAfter(attempted) is TimeSpan wait)
            {
                int seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
                Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                HttpContext.Describe($"Sign-in for \"{attempted}\" refused: too many failed attempts.", "user", attempted);
                return StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    message = $"Too many failed sign-ins for this account. Try again in {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} minute(s).",
                });
            }

            try
            {
                var result = await _authService.LoginAsync(request, cancellationToken);
                if (counted) _throttle.Succeeded(attempted);
                _brokerStates.EndBrowserSession(HttpContext);

                HttpContext.AttributeTo(result.User.Id, result.User.UserName, result.User.Role);
                HttpContext.Describe(
                    $"{result.User.UserName} signed in ({result.User.Role}).",
                    "user",
                    result.User.Id.ToString());

                return Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                if (counted) _throttle.Failed(attempted);
                HttpContext.Describe($"Failed sign-in for \"{attempted}\".", "user", attempted);
                return BadRequest(new { message = ex.Message });
            }
        }

        /// <summary>
        /// Anonymous by necessity: the caller's access token has expired, which
        /// is the whole reason for the call. The refresh token in the body is
        /// itself the credential, and is verified against the stored session.
        /// </summary>
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitPolicies.SignIn)]
        [HttpPost("refresh")]
        [ViewerMayCall("Keeping the session it already has.")]
        public async Task<IActionResult> Refresh(
            [FromBody] RefreshTokenRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var result = await _authService.RefreshAsync(request, cancellationToken);

                HttpContext.AttributeTo(result.User.Id, result.User.UserName, result.User.Role);
                HttpContext.Describe(
                    $"{result.User.UserName} refreshed their session.",
                    "user",
                    result.User.Id.ToString());

                return Ok(result);
            }
            catch (RefreshTokenException ex)
            {
                HttpContext.Describe("A refresh token was refused.");
                return StatusCode(ex.Retryable ? 409 : 401, new { message = ex.Message, code = ex.Code });
            }
            catch (InvalidOperationException ex)
            {
                // A refused refresh is how a revoked session shows up: the token
                // was cut off and something still tried to come back on it.
                HttpContext.Describe("A refresh token was refused.");
                return BadRequest(new { message = ex.Message });
            }
        }

        /// <summary>
        /// A refresh token proves possession even after the access JWT expires. Anonymous callers
        /// can only revoke the family of that credential; authenticated callers are also bound to their session.
        /// </summary>
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitPolicies.SignIn)]
        [HttpPost("logout")]
        [ViewerMayCall("Signing out.")]
        public async Task<IActionResult> Logout(
            [FromBody] LogoutRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                _brokerStates.EndBrowserSession(HttpContext);
                await _authService.LogoutAsync(request, User.GetUserId(), User.GetSessionId(), cancellationToken);
                return Ok(new { message = "Logged out successfully." });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        /// <summary>
        /// Lists every account. Admin-only: it exposes usernames, emails and
        /// allocated capital across all traders.
        /// </summary>
        [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
        [HttpGet]
        public async Task<IActionResult> GetAll(CancellationToken cancellationToken)
        {
            var result = await _authService.GetAllUsersAsync(cancellationToken);
            return Ok(result);
        }

        [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
        [HttpGet("{id}")]
        public async Task<IActionResult> GetById(long id, CancellationToken cancellationToken)
        {
            var result = await _authService.GetUserByIdAsync(id, cancellationToken);
            if (result is null)
                return NotFound(new { message = "User not found." });

            return Ok(result);
        }

        [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
        [HttpDelete("{username}")]
        public async Task<IActionResult> DeleteByUsername(string username, CancellationToken cancellationToken)
        {
            if (username == User.GetUserName())
                return BadRequest(new { message = "You cannot delete your own account." });
            try
            {
                var success = await _authService.DeleteUserByUsernameAsync(username, cancellationToken);
                if (!success) return NotFound(new { message = "User not found." });
                return Ok(new { message = $"User '{username}' deleted successfully." });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [Authorize]
        [HttpGet("me")]
        public async Task<IActionResult> Me(CancellationToken cancellationToken)
        {
            var sub = User.FindFirstValue(JwtRegisteredClaimNames.Sub)
                      ?? User.FindFirstValue(ClaimTypes.NameIdentifier);

            if (string.IsNullOrWhiteSpace(sub) || !long.TryParse(sub, out var userId))
                return Unauthorized();

            var result = await _authService.GetMeAsync(userId, cancellationToken);
            if (result is null)
                return NotFound(new { message = "User not found." });

            return Ok(result);
        }

    }
}
