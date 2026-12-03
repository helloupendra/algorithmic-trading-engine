using AlgoTrading.Infrastructure.Providers.Dhan;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/technical</c>: the console's <c>GET api/Dhan/technical</c>, behind the gateway's token: Dhan's
/// indicators (SMA/EMA 5–200, RSI, MACD, Stochastic, ATR, ADX, pivots…) for an NSE share or an index, on daily or
/// 1/5/15-minute candles, with Dhan's own reading of each.
/// </summary>
/// <remarks>
/// The only gateway endpoint that calls out: one Dhan call per symbol and interval at most every 30 s (1-minute) to
/// 10 min (daily), within the desk's daily ceiling (<c>Dhan:Technical:MaxCallsPerDay</c>), through the same cache and
/// rate gate as the console's endpoint.
/// </remarks>
public sealed class GatewayTechnical(DataGatewaySymbols symbols, DhanTechnicalReader reader)
{
    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("symbol", "interval");
        var symbol = await symbols.ResolveAsync(query.Required("symbol", 40, "RELIANCE"), "symbol", cancellationToken);

        string timeframe;
        try
        {
            timeframe = DhanTechnicalTimeframe.Parse(query.Text("interval", 10));
        }
        catch (ArgumentException)
        {
            throw DataGatewayRefusal.BadRequest("interval is D (daily, the default), 1, 5 or 15 (minutes).");
        }

        DhanTechnicalLookup lookup;
        try
        {
            var resolved = await reader.ResolveAsync(symbol.Symbol, cancellationToken);
            lookup = await reader.GetAsync(resolved, timeframe, cancellationToken);
        }
        catch (DhanTechnicalSymbolException ex)
        {
            throw ex.NotFound ? DataGatewayRefusal.NotFound(ex.Message) : DataGatewayRefusal.BadRequest(ex.Message);
        }
        catch (DhanTechnicalBudgetException ex)
        {
            throw new DataGatewayRefusal(StatusCodes.Status429TooManyRequests, ex.Message);
        }
        catch (Exception ex) when (ex is DhanApiException or HttpRequestException)
        {
            throw new DataGatewayRefusal(StatusCodes.Status502BadGateway, $"Dhan did not answer the Technical Data call: {Text(ex.Message, 200)}");
        }

        return new DataGatewayAnswer
        {
            Dataset = "technical",
            AsOfIst = Ist(lookup.Answer.FetchedUtc),
            Source = "Dhan Technical Data (POST /v2/data/technical), asked now or within the last candle (cached)",
            Query = new { symbol = symbol.Symbol, interval = timeframe },
            Rows = lookup.Answer.Values.Count + lookup.Answer.Pivots.Count,
            Note = "asOfIst is when Dhan answered; its values are as of its latest closed candle, which it does not name. Daily values can be a session behind.",
            Data = DhanTechnicalView.Build(lookup),
        };
    }
}
