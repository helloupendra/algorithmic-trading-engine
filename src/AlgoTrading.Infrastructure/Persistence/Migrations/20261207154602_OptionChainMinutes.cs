using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OptionChainMinutes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "option_chain_minutes",
                columns: table => new
                {
                    Underlying = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExpiryDate = table.Column<DateOnly>(type: "date", nullable: false),
                    MinuteUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CapturedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SpotPrice = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    Forward = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    ForwardBasis = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    ForwardStrikes = table.Column<short>(type: "smallint", nullable: false),
                    YearsToExpiry = table.Column<double>(type: "double precision", nullable: false),
                    AtmStrike = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    AtmIv = table.Column<float>(type: "real", nullable: true),
                    AtmCallIv = table.Column<float>(type: "real", nullable: true),
                    AtmPutIv = table.Column<float>(type: "real", nullable: true),
                    VendorAtmIv = table.Column<float>(type: "real", nullable: true),
                    StraddlePrice = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    StraddleBasis = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    SpotAtmStrike = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    SpotStraddleLtp = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    Skew25 = table.Column<float>(type: "real", nullable: true),
                    TotalCallOi = table.Column<long>(type: "bigint", nullable: true),
                    TotalPutOi = table.Column<long>(type: "bigint", nullable: true),
                    TotalCallOiChange = table.Column<long>(type: "bigint", nullable: true),
                    TotalPutOiChange = table.Column<long>(type: "bigint", nullable: true),
                    TotalCallVolume = table.Column<long>(type: "bigint", nullable: true),
                    TotalPutVolume = table.Column<long>(type: "bigint", nullable: true),
                    Pcr = table.Column<float>(type: "real", nullable: true),
                    PcrVolume = table.Column<float>(type: "real", nullable: true),
                    MaxPain = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    CallWall = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    CallWallOi = table.Column<long>(type: "bigint", nullable: true),
                    PutWall = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    PutWallOi = table.Column<long>(type: "bigint", nullable: true),
                    StrikeCount = table.Column<short>(type: "smallint", nullable: false),
                    PricedStrikeCount = table.Column<short>(type: "smallint", nullable: false),
                    Strikes = table.Column<double[]>(type: "double precision[]", nullable: false),
                    CallPrice = table.Column<float?[]>(type: "real[]", nullable: false),
                    PutPrice = table.Column<float?[]>(type: "real[]", nullable: false),
                    CallIv = table.Column<float?[]>(type: "real[]", nullable: false),
                    PutIv = table.Column<float?[]>(type: "real[]", nullable: false),
                    Iv = table.Column<float?[]>(type: "real[]", nullable: false),
                    CallDelta = table.Column<float?[]>(type: "real[]", nullable: false),
                    PutDelta = table.Column<float?[]>(type: "real[]", nullable: false),
                    Gamma = table.Column<float?[]>(type: "real[]", nullable: false),
                    Vega = table.Column<float?[]>(type: "real[]", nullable: false),
                    Theta = table.Column<float?[]>(type: "real[]", nullable: false),
                    CallVendorIv = table.Column<float?[]>(type: "real[]", nullable: false),
                    PutVendorIv = table.Column<float?[]>(type: "real[]", nullable: false),
                    CallOi = table.Column<long?[]>(type: "bigint[]", nullable: false),
                    PutOi = table.Column<long?[]>(type: "bigint[]", nullable: false),
                    CallOiChange = table.Column<long?[]>(type: "bigint[]", nullable: false),
                    PutOiChange = table.Column<long?[]>(type: "bigint[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_option_chain_minutes", x => new { x.Underlying, x.ExpiryDate, x.MinuteUtc });
                });

            // A hypertable by minute in week chunks: a session of the nearest
            // expiry is about 375 rows, and every read is one underlying and
            // expiry over a range of minutes, which the primary key already
            // serves, so no default time index.
            //
            // Compressed, a batch is one underlying's one expiry in minute
            // order, the order a day's smile, heat-map or alert reads it in.
            // The backfill writes into weeks already compressed, as the option
            // bars' backfill does (TimescaleWrites.LiftDecompressionLimit). No
            // retention policy: the rows are derived, but refilling them is a
            // night's work.
            migrationBuilder.Sql(@"SELECT create_hypertable('option_chain_minutes', 'MinuteUtc', chunk_time_interval => INTERVAL '7 days', create_default_indexes => false, migrate_data => true);");
            migrationBuilder.Sql(@"
                ALTER TABLE option_chain_minutes SET (
                    timescaledb.compress,
                    timescaledb.compress_segmentby = '""Underlying"", ""ExpiryDate""',
                    timescaledb.compress_orderby = '""MinuteUtc""'
                );
            ");
            migrationBuilder.Sql(@"SELECT add_compression_policy('option_chain_minutes', compress_after => INTERVAL '7 days');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping a hypertable removes its chunks and its compression policy with it.
            migrationBuilder.DropTable(
                name: "option_chain_minutes");
        }
    }
}
