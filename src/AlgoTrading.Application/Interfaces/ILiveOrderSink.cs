namespace AlgoTrading.Application.Interfaces;

/// <summary>
/// One paper fill, told to the live router after it is committed. The router
/// decides whether the script it belongs to trades at the broker; for most
/// scripts it does nothing.
/// </summary>
/// <param name="Lots">The paper leg's quantity, in lots.</param>
/// <param name="ClosedPosition">The leg closed the paper position in that contract.</param>
/// <param name="Reason">Why a system close happened (stop, target, kill switch, square-off), when it was one.</param>
public sealed record LiveBookedFill(
    long RunId,
    long UserId,
    string StrategyName,
    string RunSymbol,
    long SignalId,
    string SignalType,
    string? Reason,
    string? SignalMetadataJson,
    string Symbol,
    string Side,
    int Lots,
    decimal PaperPrice,
    bool ClosedPosition,
    DateTime AtUtc);

/// <summary>
/// Where paper fills go after they are booked, for the live router.
/// </summary>
/// <remarks>
/// Must return at once and never throw: a paper fill is already booked when it
/// is told here, and the live side cannot slow it down or undo it.
/// </remarks>
public interface ILiveOrderSink
{
    void Booked(LiveBookedFill fill);
}
