using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OptionContractBars : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "option_contract_bars",
                columns: table => new
                {
                    Symbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Resolution = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    BarStartUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Underlying = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExpiryDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Strike = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    OptionType = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                    Open = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    High = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    Low = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    Close = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    Volume = table.Column<long>(type: "bigint", nullable: false),
                    OpenInterest = table.Column<long>(type: "bigint", nullable: true),
                    SourceKey = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_option_contract_bars", x => new { x.Symbol, x.Resolution, x.BarStartUtc });
                });

            migrationBuilder.CreateIndex(
                name: "ix_option_contract_bars_underlying_time",
                table: "option_contract_bars",
                columns: new[] { "Underlying", "BarStartUtc" });

            // A hypertable like option_history_bars. The evening's pull writes
            // about ten thousand contracts' days, some 3.7 million rows, once,
            // and then they are only read.
            //
            // One-day chunks, because the Drive archive (scripts/archive_to_drive.py)
            // copies and frees a hypertable a UTC day at a time by its chunks; the
            // NSE session, 03:45 to 10:15 UTC, sits inside one.
            //
            // Compressed after three days, segmented by stock (about 16,000 rows a
            // segment a day) and ordered by contract, then time, so a compressed
            // batch is mostly one contract's minutes in order. A catch-up pull of
            // an older day still inserts into a compressed chunk.
            //
            // No retention policy: these minutes are on Dhan only while the
            // contract is listed.
            migrationBuilder.Sql(@"SELECT create_hypertable('option_contract_bars', 'BarStartUtc', chunk_time_interval => INTERVAL '1 day', migrate_data => true);");
            migrationBuilder.Sql(@"
                ALTER TABLE option_contract_bars SET (
                    timescaledb.compress,
                    timescaledb.compress_segmentby = '""Underlying""',
                    timescaledb.compress_orderby = '""Symbol"", ""BarStartUtc""'
                );
            ");
            migrationBuilder.Sql(@"SELECT add_compression_policy('option_contract_bars', compress_after => INTERVAL '3 days');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping a hypertable removes its chunks and its compression policy with it.
            migrationBuilder.DropTable(
                name: "option_contract_bars");
        }
    }
}
