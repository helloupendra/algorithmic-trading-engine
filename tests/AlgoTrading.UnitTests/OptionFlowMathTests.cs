using AlgoTrading.Contracts.OptionChain;
using AlgoTrading.Infrastructure.Services.ChainMetrics;
using static AlgoTrading.Infrastructure.Services.ChainMetrics.OptionFlowMath;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The flow chart's arithmetic, worked by hand: delta-weighted open interest and
/// volume over the strikes near the money, the walls, the futures volume z-score
/// and the four-point score. Small enough to check on paper.
/// </summary>
public class OptionFlowMathTests
{
    private static readonly DateTime Open = new(2026, 12, 11, 3, 45, 0, DateTimeKind.Utc); // 09:15 IST

    private static Capture At(int minute, decimal spot, params Leg[] legs)
        => new(minute, Open.AddMinutes(minute).AddSeconds(30), spot, legs);

    private static Leg Ce(decimal k, long oi, long vol, double? delta) => new(k, true, oi, vol, delta);
    private static Leg Pe(decimal k, long oi, long vol, double? delta) => new(k, false, oi, vol, delta);

    [Fact]
    public void The_strike_step_is_the_usual_gap()
    {
        Assert.Equal(50m, StrikeStep([25000m, 25050m, 25100m, 25200m, 25250m]));
        Assert.Equal(100m, StrikeStep([59000m, 59100m, 59200m]));
        Assert.Equal(50m, StrikeStep([25000m]));
    }

    [Fact]
    public void Open_interest_is_weighed_from_the_sessions_first_reading_and_puts_count_for_calls()
    {
        var minutes = Minutes(
        [
            At(0, 25700m, Ce(25700m, 1_000, 100, 0.5), Pe(25700m, 2_000, 100, -0.5)),
            // Calls +400 at delta 0.6, puts +1,000 at delta -0.4:
            // OI x delta = 1,000 x 0.4 - 400 x 0.6 = 160.
            At(1, 25720m, Ce(25700m, 1_400, 150, 0.6), Pe(25700m, 3_000, 180, -0.4)),
        ], 50m);

        Assert.Equal(0.0, minutes[0].OiDelta);
        Assert.Equal(160, minutes[1].OiDelta, 6);
    }

    [Fact]
    public void A_minutes_volume_is_the_cumulative_less_the_previous_reading()
    {
        var minutes = Minutes(
        [
            // First capture: the whole cumulative volume counts. 100 x 0.5 - 300 x 0.5 = -100.
            At(0, 25700m, Ce(25700m, 1_000, 100, 0.5), Pe(25700m, 1_000, 300, -0.5)),
            // Next: calls traded 250, puts 20. 250 x 0.6 - 20 x 0.4 = 142.
            At(1, 25720m, Ce(25700m, 1_000, 350, 0.6), Pe(25700m, 1_000, 320, -0.4)),
            // A cumulative that goes backwards is read as nothing traded, not as negative volume.
            At(2, 25720m, Ce(25700m, 1_000, 340, 0.6), Pe(25700m, 1_000, 320, -0.4)),
        ], 50m);

        Assert.Equal(-100, minutes[0].VolumeDelta, 6);
        Assert.Equal(142, minutes[1].VolumeDelta, 6);
        Assert.Equal(0, minutes[2].VolumeDelta, 6);
    }

    [Fact]
    public void A_strike_first_seen_later_does_not_count_its_whole_day_as_one_minute()
    {
        var minutes = Minutes(
        [
            At(0, 25700m, Ce(25700m, 1_000, 100, 0.5)),
            At(1, 25700m, Ce(25700m, 1_000, 100, 0.5), Ce(25750m, 900, 50_000, 0.45)),
        ], 50m);

        Assert.Equal(0, minutes[1].VolumeDelta, 6);
    }

    [Fact]
    public void Only_strikes_near_the_money_are_summed_and_a_leg_without_delta_is_left_out()
    {
        var minutes = Minutes(
        [
            At(0, 25700m, Ce(25700m, 0, 0, 0.5), Ce(26300m, 0, 0, 0.1), Pe(25650m, 0, 0, null)),
            // 26,300 is 12 strikes away (window is 10): out. The 25,650 put has no delta: out.
            At(1, 25700m, Ce(25700m, 100, 10, 0.5), Ce(26300m, 10_000, 9_000, 0.1), Pe(25650m, 5_000, 5_000, null)),
        ], 50m);

        Assert.Equal(-50, minutes[1].OiDelta, 6);
        Assert.Equal(5, minutes[1].VolumeDelta, 6);
        Assert.False(minutes[1].WindowOi.ContainsKey((26300m, true)));
        Assert.True(minutes[1].WindowOi.ContainsKey((25650m, false)));
    }

    [Fact]
    public void Walls_are_the_heaviest_calls_above_spot_and_puts_below_over_every_strike_read()
    {
        var minutes = Minutes(
        [
            At(0, 25720m,
                Ce(25700m, 9_000, 0, 0.6), Ce(25800m, 3_000, 0, 0.4), Ce(26300m, 5_000, 0, 0.1),
                Pe(25700m, 4_000, 0, -0.4), Pe(25600m, 6_000, 0, -0.3), Pe(25800m, 9_999, 0, -0.6)),
        ], 50m);

        Assert.Equal(26300m, minutes[0].CallWall);   // outside the window, still a wall
        Assert.Equal(5_000L, minutes[0].CallWallOi);
        Assert.Equal(25600m, minutes[0].PutWall);
        Assert.Equal(6_000L, minutes[0].PutWallOi);
        Assert.Equal((4_000 + 6_000 + 9_999) / 17_000.0, minutes[0].Pcr!.Value, 6);
    }

    [Fact]
    public void A_candle_has_volume_only_when_four_fifths_of_its_minutes_were_recorded()
    {
        var four = new Dictionary<int, long> { [0] = 10, [1] = 10, [2] = 10, [4] = 10 };
        var three = new Dictionary<int, long> { [0] = 10, [1] = 10, [4] = 10 };
        Assert.Equal(40L, CandleVolume(four, 0, 4));
        Assert.Null(CandleVolume(three, 0, 4));
    }

    [Fact]
    public void The_volume_z_score_uses_the_last_twenty_and_the_population_spread()
    {
        var history = Enumerable.Repeat(100L, 10).Concat(Enumerable.Repeat(200L, 10)).ToList(); // mean 150, sd 50
        Assert.Equal(1.0, VolumeZ(history, 200)!.Value, 9);
        Assert.Equal(-1.0, VolumeZ([999L, .. history], 100)!.Value, 9);   // the 21st back is ignored
        Assert.Null(VolumeZ(history.Take(19).ToList(), 200));
        Assert.Null(VolumeZ(Enumerable.Repeat(0L, 20).ToList(), 5));
        Assert.Null(VolumeZ(Enumerable.Repeat(7L, 20).ToList(), 9));
    }

    [Fact]
    public void Points_go_to_the_side_each_reading_favours()
    {
        var up = new OptionFlowCandleResponse { Open = 100, Close = 110, VolumeZ = 0.8, OiChange = 5, OiDelta = 3, VolumeDelta = -2 };
        Score(up);
        Assert.Equal(new[] { "volume", "fresh", "oiDelta" }, up.Call);
        Assert.Equal(new[] { "volDelta" }, up.Put);

        // Volume below normal: no fresh-money point even though OI rose; z under 0.5: no volume point.
        var quiet = new OptionFlowCandleResponse { Open = 110, Close = 100, VolumeZ = -0.1, OiChange = 5, OiDelta = -1, VolumeDelta = -1 };
        Score(quiet);
        Assert.Empty(quiet.Call);
        Assert.Equal(new[] { "oiDelta", "volDelta" }, quiet.Put);

        // A doji moves to neither side, so the two candle-direction points stay unscored.
        var doji = new OptionFlowCandleResponse { Open = 100, Close = 100, VolumeZ = 3, OiChange = 5 };
        Score(doji);
        Assert.Empty(doji.Call);
        Assert.Empty(doji.Put);
    }

    [Fact]
    public void Candles_roll_up_the_minutes_and_reach_into_the_previous_session_for_the_z_score()
    {
        // Ten minutes of index: two 5-minute candles, the first up and the second down.
        var index = Enumerable.Range(0, 10)
            .Select(m => new Bar(m, 100 + (m < 5 ? m : 10 - m), 101 + (m < 5 ? m : 10 - m), 99 + (m < 5 ? m : 10 - m), 100.5m + (m < 5 ? m : 9 - m)))
            .ToList();
        var future = Enumerable.Range(0, 10).ToDictionary(m => m, m => m < 5 ? 40L : 10L);   // 200 then 50
        var previous = Enumerable.Range(0, 20).Select(i => i % 2 == 0 ? 50L : 150L).ToList();  // mean 100, sd 50

        var chain = Minutes(
        [
            At(4, 101m, Ce(100m, 1_000, 500, 0.5), Pe(100m, 1_000, 100, -0.5)),
            At(9, 100m, Ce(100m, 1_400, 600, 0.5), Pe(100m, 1_100, 900, -0.5)),
        ], 50m);

        var candles = Candles(index, future, previous, chain, 5, Open, throughMinute: 9);

        Assert.Equal(2, candles.Count);
        var (first, second) = (candles[0], candles[1]);
        Assert.Equal(Open, first.StartUtc);
        Assert.Equal(100m, first.Open);
        Assert.Equal(105m, first.High);
        Assert.Equal(200L, first.FutureVolume);
        Assert.Equal(2.0, first.VolumeZ!.Value, 9);
        Assert.Null(first.OiChange);                 // no candle before it
        Assert.Equal(new[] { "volume", "volDelta" }, first.Call);

        // The second candle's history now ends with the first candle's 200.
        Assert.Equal(50L, second.FutureVolume);
        var expected = VolumeZ([.. previous, 200L], 50)!.Value;
        Assert.Equal(expected, second.VolumeZ!.Value, 9);
        Assert.Equal(500.0, second.OiChange);          // +400 calls, +100 puts
        // OI x delta since the first capture: 100 x 0.5 - 400 x 0.5 = -150.
        Assert.Equal(-150.0, second.OiDelta);
        // Calls traded 100, puts 800: 100 x 0.5 - 800 x 0.5 = -350.
        Assert.Equal(-350.0, second.VolumeDelta);
        Assert.Contains("oiDelta", second.Put);
        Assert.Contains("volDelta", second.Put);
        Assert.True(first.Complete && second.Complete);
    }

    [Fact]
    public void A_forming_candle_is_marked_and_kept_out_of_the_z_history()
    {
        var index = Enumerable.Range(0, 7).Select(m => new Bar(m, 100, 101, 99, 100)).ToList();
        var future = Enumerable.Range(0, 7).ToDictionary(m => m, _ => 10L);
        var previous = Enumerable.Repeat(50L, 10).Concat(Enumerable.Repeat(70L, 10)).ToList();

        var candles = Candles(index, future, previous, [], 5, Open, throughMinute: 6);

        Assert.True(candles[0].Complete);
        Assert.False(candles[1].Complete);
        Assert.Equal(20L, candles[1].FutureVolume);   // the two finished minutes of the forming candle
        Assert.Null(candles[1].OiDelta);             // no chain read
        Assert.Empty(candles[1].Call);
    }
}
