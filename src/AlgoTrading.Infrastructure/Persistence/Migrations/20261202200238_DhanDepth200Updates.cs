using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DhanDepth200Updates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dhan_depth200_updates",
                columns: table => new
                {
                    ReceivedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SecurityId = table.Column<long>(type: "bigint", nullable: false),
                    Side = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Seq = table.Column<long>(type: "bigint", nullable: false),
                    SessionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ExchangeSegment = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Symbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Connection = table.Column<short>(type: "smallint", nullable: false),
                    PricesPaise = table.Column<int[]>(type: "integer[]", nullable: false),
                    Quantities = table.Column<int[]>(type: "integer[]", nullable: false),
                    Orders = table.Column<int[]>(type: "integer[]", nullable: false),
                    BestPricePaise = table.Column<int>(type: "integer", nullable: true),
                    BestQuantity = table.Column<int>(type: "integer", nullable: true),
                    EdgePricePaise = table.Column<int>(type: "integer", nullable: true),
                    Levels = table.Column<short>(type: "smallint", nullable: false),
                    TotalQuantity = table.Column<long>(type: "bigint", nullable: false),
                    TotalOrders = table.Column<long>(type: "bigint", nullable: false),
                    Raw = table.Column<byte[]>(type: "bytea", nullable: true),
                    ResponseCode = table.Column<short>(type: "smallint", nullable: true),
                    ReasonCode = table.Column<int>(type: "integer", nullable: true),
                    Note = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dhan_depth200_updates", x => new { x.SecurityId, x.ReceivedUtc, x.Side, x.Seq });
                });

            // A hypertable like live_ticks: one-day chunks, compressed once two
            // days old. A day of the NIFTY future is one chunk of some 200 MB at
            // ten packets a second a side (docs/modules/dhan_connector.md,
            // "200-level depth"), and the Drive archive copies and frees whole
            // UTC days (scripts/archive_to_drive.py), which one-day chunks make
            // one chunk each.
            //
            // No default time index: the primary key (SecurityId, ReceivedUtc,
            // Side, Seq) already serves every read, and a second index would cost
            // about 30 bytes a row until compression.
            //
            // Compressed, a batch is one side of one instrument in order, which
            // is how a book is rebuilt. No retention policy: depth is recorded
            // nowhere else.
            migrationBuilder.Sql(@"SELECT create_hypertable('dhan_depth200_updates', 'ReceivedUtc', chunk_time_interval => INTERVAL '1 day', create_default_indexes => false, migrate_data => true);");
            migrationBuilder.Sql(@"
                ALTER TABLE dhan_depth200_updates SET (
                    timescaledb.compress,
                    timescaledb.compress_segmentby = '""SecurityId"", ""Side""',
                    timescaledb.compress_orderby = '""ReceivedUtc"", ""Seq""'
                );
            ");
            migrationBuilder.Sql(@"SELECT add_compression_policy('dhan_depth200_updates', compress_after => INTERVAL '2 days');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping a hypertable removes its chunks and its compression policy with it.
            migrationBuilder.DropTable(
                name: "dhan_depth200_updates");
        }
    }
}
