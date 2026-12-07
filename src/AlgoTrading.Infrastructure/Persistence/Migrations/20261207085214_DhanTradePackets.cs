using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DhanTradePackets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dhan_trade_packets",
                columns: table => new
                {
                    ReceivedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SecurityId = table.Column<long>(type: "bigint", nullable: false),
                    Seq = table.Column<long>(type: "bigint", nullable: false),
                    SessionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ExchangeSegment = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Symbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Connection = table.Column<short>(type: "smallint", nullable: false),
                    ResponseCode = table.Column<short>(type: "smallint", nullable: true),
                    LastPricePaise = table.Column<int>(type: "integer", nullable: true),
                    LastQuantity = table.Column<int>(type: "integer", nullable: true),
                    TradeTimeRaw = table.Column<long>(type: "bigint", nullable: true),
                    TradeTimeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Volume = table.Column<long>(type: "bigint", nullable: true),
                    VolumeDelta = table.Column<long>(type: "bigint", nullable: true),
                    AvgPricePaise = table.Column<int>(type: "integer", nullable: true),
                    TotalBuyQuantity = table.Column<long>(type: "bigint", nullable: true),
                    TotalSellQuantity = table.Column<long>(type: "bigint", nullable: true),
                    BidPricePaise = table.Column<int>(type: "integer", nullable: true),
                    BidQuantity = table.Column<int>(type: "integer", nullable: true),
                    AskPricePaise = table.Column<int>(type: "integer", nullable: true),
                    AskQuantity = table.Column<int>(type: "integer", nullable: true),
                    PriorBidPaise = table.Column<int>(type: "integer", nullable: true),
                    PriorAskPaise = table.Column<int>(type: "integer", nullable: true),
                    Raw = table.Column<byte[]>(type: "bytea", nullable: true),
                    ReasonCode = table.Column<int>(type: "integer", nullable: true),
                    Note = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dhan_trade_packets", x => new { x.SecurityId, x.ReceivedUtc, x.Seq });
                });

            // A hypertable like dhan_depth200_updates: one-day chunks, compressed
            // once two days old. A session of the NIFTY future is some 100,000
            // rows and 25 MB before compression (docs/modules/dhan_connector.md,
            // "NIFTY future trades for the footprint"), one chunk a day, and the
            // Drive archive copies and frees whole UTC days
            // (scripts/archive_to_drive.py), which one-day chunks make one chunk
            // each.
            //
            // No default time index: the primary key (SecurityId, ReceivedUtc,
            // Seq) is already the "one instrument, one minute" read a footprint
            // bar makes, and a second index would cost some 30 bytes a row until
            // compression.
            //
            // Compressed, a batch is one instrument in the order the packets
            // came, which is the order a footprint replays them in. No retention
            // policy: these packets are recorded nowhere else.
            migrationBuilder.Sql(@"SELECT create_hypertable('dhan_trade_packets', 'ReceivedUtc', chunk_time_interval => INTERVAL '1 day', create_default_indexes => false, migrate_data => true);");
            migrationBuilder.Sql(@"
                ALTER TABLE dhan_trade_packets SET (
                    timescaledb.compress,
                    timescaledb.compress_segmentby = '""SecurityId""',
                    timescaledb.compress_orderby = '""ReceivedUtc"", ""Seq""'
                );
            ");
            migrationBuilder.Sql(@"SELECT add_compression_policy('dhan_trade_packets', compress_after => INTERVAL '2 days');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping a hypertable removes its chunks and its compression policy with it.
            migrationBuilder.DropTable(
                name: "dhan_trade_packets");
        }
    }
}
