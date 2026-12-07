namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// Black-76: the price, implied volatility and greeks of a European option on a
/// forward. The one pricing model the chain metrics use.
/// </summary>
/// <remarks>
/// <para>
/// An index option settles in cash on the index at expiry, so its price follows
/// the forward, not the spot. Pricing it on the spot needs a guess at the rate
/// and the dividends, and a guess that is off makes the call and the put at one
/// strike disagree: at 12:59 IST on 7 Dec 2026 the vendor's IV for NIFTY's
/// 8 Dec 25,800 call was 15.28% and for the put 14.41%. On the forward read from
/// the chain itself (put-call parity, <see cref="ChainForward"/>), both are 16.4%.
/// </para>
/// <para>
/// <c>call = e^(-rT) [F N(d1) - K N(d2)]</c>, <c>put = e^(-rT) [K N(-d2) - F N(-d1)]</c>,
/// <c>d1 = [ln(F/K) + sigma^2 T / 2] / (sigma sqrt T)</c>, <c>d2 = d1 - sigma sqrt T</c>.
/// Time is in years of 365 calendar days; theta is per calendar day and vega per
/// one point of volatility, in premium points, as the chain recorder's greeks are.
/// </para>
/// </remarks>
public static class Black76
{
    /// <summary>The narrowest volatility the solver searches from (0.01%).</summary>
    public const double MinVolatility = 0.0001;

    /// <summary>The widest volatility the solver reports (500%); past it a price is noise.</summary>
    public const double MaxVolatility = 5.0;

    /// <summary>Bisection steps: 5 / 2^60 is far below any quoted precision.</summary>
    private const int SolverSteps = 60;

    /// <summary>Price and greeks of one option, per unit of the underlying.</summary>
    /// <param name="Delta">Change in price per point of the forward.</param>
    /// <param name="Gamma">Change in delta per point of the forward.</param>
    /// <param name="ThetaPerDay">Change in price over one calendar day, all else held.</param>
    /// <param name="VegaPerVolPoint">Change in price per one point (1%) of volatility.</param>
    public readonly record struct Result(double Price, double Delta, double Gamma, double ThetaPerDay, double VegaPerVolPoint);

    /// <summary>The Black-76 price; NaN when the inputs cannot define one.</summary>
    public static double Price(bool isCall, double forward, double strike, double years, double sigma, double rate = 0.0)
    {
        if (!Valid(forward, strike, years, sigma, rate)) return double.NaN;
        double sd = sigma * Math.Sqrt(years);
        double d1 = (Math.Log(forward / strike) + 0.5 * sd * sd) / sd;
        double d2 = d1 - sd;
        double discount = Math.Exp(-rate * years);
        return isCall
            ? discount * (forward * NormalCdf(d1) - strike * NormalCdf(d2))
            : discount * (strike * NormalCdf(-d2) - forward * NormalCdf(-d1));
    }

    /// <summary>Price and greeks; null when the inputs cannot define them.</summary>
    public static Result? Evaluate(bool isCall, double forward, double strike, double years, double sigma, double rate = 0.0)
    {
        if (!Valid(forward, strike, years, sigma, rate)) return null;

        double sqrtT = Math.Sqrt(years);
        double sd = sigma * sqrtT;
        double d1 = (Math.Log(forward / strike) + 0.5 * sd * sd) / sd;
        double d2 = d1 - sd;
        double discount = Math.Exp(-rate * years);
        double density = NormalPdf(d1);

        double price = isCall
            ? discount * (forward * NormalCdf(d1) - strike * NormalCdf(d2))
            : discount * (strike * NormalCdf(-d2) - forward * NormalCdf(-d1));
        double delta = isCall ? discount * NormalCdf(d1) : discount * (NormalCdf(d1) - 1.0);
        double gamma = discount * density / (forward * sd);
        double vega = discount * forward * density * sqrtT;

        // dV/dt with the forward held: the decay of the time value, plus the
        // carry of the discount factor (r times the price), which is zero at r = 0.
        double thetaAnnual = -discount * forward * density * sigma / (2.0 * sqrtT) + rate * price;

        return new Result(price, delta, gamma, thetaAnnual / 365.0, vega / 100.0);
    }

    /// <summary>
    /// The volatility (a fraction) at which Black-76 prices the option at
    /// <paramref name="price"/>. Null when none can: the price is at or below
    /// the option's value with no time value left, at or above what it could
    /// ever be worth, or past <see cref="MaxVolatility"/>.
    /// </summary>
    /// <remarks>
    /// Bisection rather than Newton: the price rises with volatility everywhere,
    /// so halving a bracket always converges, where a Newton step divides by a
    /// vega that is almost zero far from the money and runs away.
    /// </remarks>
    public static double? ImpliedVolatility(bool isCall, double price, double forward, double strike, double years, double rate = 0.0)
    {
        if (!(price > 0) || !Valid(forward, strike, years, MinVolatility, rate)) return null;

        double low = MinVolatility, high = MaxVolatility;
        double atLow = Price(isCall, forward, strike, years, low, rate);
        double atHigh = Price(isCall, forward, strike, years, high, rate);
        if (!(price > atLow) || !(price < atHigh)) return null;

        for (int i = 0; i < SolverSteps; i++)
        {
            double mid = 0.5 * (low + high);
            if (Price(isCall, forward, strike, years, mid, rate) > price) high = mid;
            else low = mid;
        }

        return 0.5 * (low + high);
    }

    /// <summary>
    /// The standard normal distribution function, to about 1e-15: Hart's (1968)
    /// double-precision rational approximation as given by G. West, "Better
    /// approximations to cumulative normal functions" (Wilmott, 2005).
    /// </summary>
    public static double NormalCdf(double x)
    {
        double z = Math.Abs(x);
        double tail;
        if (z > 37.0)
        {
            tail = 0.0;
        }
        else
        {
            double e = Math.Exp(-z * z / 2.0);
            if (z < 7.07106781186547)
            {
                double n = 3.52624965998911E-02 * z + 0.700383064443688;
                n = n * z + 6.37396220353165;
                n = n * z + 33.912866078383;
                n = n * z + 112.079291497871;
                n = n * z + 221.213596169931;
                n = n * z + 220.206867912376;
                double d = 8.83883476483184E-02 * z + 1.75566716318264;
                d = d * z + 16.064177579207;
                d = d * z + 86.7807322029461;
                d = d * z + 296.564248779674;
                d = d * z + 637.333633378831;
                d = d * z + 793.826512519948;
                d = d * z + 440.413735824752;
                tail = e * n / d;
            }
            else
            {
                double f = z + 0.65;
                f = z + 4.0 / f;
                f = z + 3.0 / f;
                f = z + 2.0 / f;
                f = z + 1.0 / f;
                tail = e / f / 2.506628274631;
            }
        }

        return x > 0 ? 1.0 - tail : tail;
    }

    /// <summary>The standard normal density.</summary>
    public static double NormalPdf(double x) => Math.Exp(-0.5 * x * x) / Math.Sqrt(2.0 * Math.PI);

    private static bool Valid(double forward, double strike, double years, double sigma, double rate)
        => forward > 0 && strike > 0 && years > 0 && sigma > 0
           && double.IsFinite(forward) && double.IsFinite(strike) && double.IsFinite(years)
           && double.IsFinite(sigma) && double.IsFinite(rate);
}
