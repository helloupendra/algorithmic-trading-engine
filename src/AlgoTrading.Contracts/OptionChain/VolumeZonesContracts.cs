namespace AlgoTrading.Contracts.OptionChain;

/// <summary>
/// Support and resistance read from volume: the price areas of one future where
/// the most traded, above and below its price at one moment, from the minutes
/// that had closed by then and nothing later. For looking at; no script reads it.
/// </summary>
public sealed class VolumeZonesResponse
{
    public string Underlying { get; set; } = string.Empty;
    public string FutureSymbol { get; set; } = string.Empty;

    /// <summary>"fixed": the last <see cref="CandlesAsked"/> candles, across days. "session": the day alone.</summary>
    public string Mode { get; set; } = string.Empty;
    public DateOnly Day { get; set; }
    public int TimeframeMinutes { get; set; }
    public int CandlesAsked { get; set; }

    /// <summary>The candles found; fewer than asked when the contract has not traded that long.</summary>
    public int Candles { get; set; }

    /// <summary>Price rows in the profile, and the height of one in points.</summary>
    public int Rows { get; set; }
    public decimal RowSize { get; set; }

    /// <summary>The first minute used, and the end of the last: what the zones knew.</summary>
    public DateTime? FromUtc { get; set; }
    public DateTime? AsOfUtc { get; set; }

    /// <summary>The future's price then: the last closed minute's close.</summary>
    public decimal? Price { get; set; }

    /// <summary>The future's premium over the index that day, up to then, in points.</summary>
    public decimal? Basis { get; set; }

    /// <summary>The middle of the fullest row, and the window's low and high.</summary>
    public decimal? Poc { get; set; }
    public decimal? Low { get; set; }
    public decimal? High { get; set; }

    /// <summary>Why there is nothing to show, in words; null when there is.</summary>
    public string? Reason { get; set; }

    /// <summary>Highest price first: R5 to R1, then S1 to S5.</summary>
    public List<VolumeZoneResponse> Zones { get; set; } = [];

    /// <summary>The thin areas nearest the price, highest first.</summary>
    public List<VolumeGapResponse> Gaps { get; set; } = [];
}

public sealed class VolumeZoneResponse
{
    /// <summary>R1 is the nearest above the price, S1 the nearest below.</summary>
    public string Label { get; set; } = string.Empty;
    public decimal Low { get; set; }
    public decimal High { get; set; }

    /// <summary>The middle of its fullest row.</summary>
    public decimal Peak { get; set; }

    /// <summary>Its fullest row's volume as a percentage of the POC row's.</summary>
    public int Strength { get; set; }

    public decimal Thickness { get; set; }

    /// <summary>Points from the price to the zone's nearer edge; 0 with the price inside it.</summary>
    public decimal Distance { get; set; }
    public bool Inside { get; set; }
}

/// <summary>Neighbouring rows that each hold little of what the POC row holds.</summary>
public sealed class VolumeGapResponse
{
    public decimal Low { get; set; }
    public decimal High { get; set; }

    /// <summary>Points from the price to its nearer edge; 0 with the price inside it.</summary>
    public decimal Distance { get; set; }
    public bool Inside { get; set; }
}
