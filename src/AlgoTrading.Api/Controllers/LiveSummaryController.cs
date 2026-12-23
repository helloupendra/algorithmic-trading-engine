using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services.LiveTrading;
using AlgoTrading.Domain.Constants;
using Microsoft.AspNetCore.Mvc;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// What of the caller's scripts is real money: the console marks its paper
/// pages with it, and says on every sell button whether the broker's position
/// goes too. An admin reads every account; a trader their own. Changing any of
/// it stays with <see cref="LiveTradingController"/>.
/// </summary>
[RequireModule(PlatformModules.Strategies)]
[ApiController]
[Route("api/LiveTrading/summary")]
public sealed class LiveSummaryController(LiveTradingDesk desk) : ControllerBase
{
    [HttpGet]
    [ViewerRefused("Which scripts trade the owner's money, and what they hold at the broker.")]
    public async Task<ActionResult<LiveSummary>> Get(CancellationToken cancellationToken) =>
        Ok(await desk.SummaryAsync(User.ScopeUserId(null), cancellationToken));
}
