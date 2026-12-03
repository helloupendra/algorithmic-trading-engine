using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DhanGlobalStocks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dhan_global_bars",
                columns: table => new
                {
                    BarStartUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SecurityId = table.Column<long>(type: "bigint", nullable: false),
                    SessionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Ticker = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Open = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: false),
                    High = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: false),
                    Low = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: false),
                    Close = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: false),
                    DayVolume = table.Column<long>(type: "bigint", nullable: false),
                    Updates = table.Column<int>(type: "integer", nullable: false),
                    LastTradeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastReceivedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dhan_global_bars", x => new { x.SecurityId, x.BarStartUtc });
                });

            // A hypertable like the other recorded market data: one-day chunks,
            // compressed once two days old. A US session (14:30–21:00 UTC in New
            // York's winter, 13:30–20:00 in its summer) falls inside one UTC day,
            // so a night is one chunk, and the Drive archive copies and frees whole
            // UTC days (scripts/archive_to_drive.py). Twenty listings make about
            // 7,800 rows and 1.5 MB a night before compression
            // (docs/modules/dhan_connector.md, "US stocks at night").
            //
            // No default time index: the primary key (SecurityId, BarStartUtc)
            // serves every read. Compressed, a batch is one listing's night in
            // order. No retention policy: these bars are recorded nowhere else.
            migrationBuilder.Sql(@"SELECT create_hypertable('dhan_global_bars', 'BarStartUtc', chunk_time_interval => INTERVAL '1 day', create_default_indexes => false, migrate_data => true);");
            migrationBuilder.Sql(@"
                ALTER TABLE dhan_global_bars SET (
                    timescaledb.compress,
                    timescaledb.compress_segmentby = '""SecurityId""',
                    timescaledb.compress_orderby = '""BarStartUtc""'
                );
            ");
            migrationBuilder.Sql(@"SELECT add_compression_policy('dhan_global_bars', compress_after => INTERVAL '2 days');");

            migrationBuilder.CreateTable(
                name: "dhan_global_sessions",
                columns: table => new
                {
                    SessionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    SecurityId = table.Column<long>(type: "bigint", nullable: false),
                    Ticker = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    NseSymbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    NseSharesPerUnit = table.Column<decimal>(type: "numeric(10,4)", precision: 10, scale: 4, nullable: true),
                    PrevClose = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    Open = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    High = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    Low = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    Close = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    FirstTradeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastTradeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DayVolume = table.Column<long>(type: "bigint", nullable: true),
                    DhanOpen = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    DhanHigh = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    DhanLow = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    DhanClose = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    DhanOhlcReceivedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpperCircuit = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    LowerCircuit = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    High52Week = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    Low52Week = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    TradeTimeReading = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    UpdatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dhan_global_sessions", x => new { x.SessionDate, x.SecurityId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_dhan_global_sessions_Ticker_SessionDate",
                table: "dhan_global_sessions",
                columns: new[] { "Ticker", "SessionDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping a hypertable removes its chunks and its compression policy with it.
            migrationBuilder.DropTable(
                name: "dhan_global_bars");

            migrationBuilder.DropTable(
                name: "dhan_global_sessions");
        }
    }
}
