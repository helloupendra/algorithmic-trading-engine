using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DhanCasPackets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dhan_cas_packets",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ReceivedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SessionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ResponseCode = table.Column<short>(type: "smallint", nullable: true),
                    ExchangeSegment = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    SecurityId = table.Column<long>(type: "bigint", nullable: true),
                    Symbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    IndexName = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Iep = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    BuyQuantity = table.Column<long>(type: "bigint", nullable: true),
                    SellQuantity = table.Column<long>(type: "bigint", nullable: true),
                    ImbalanceQuantity = table.Column<long>(type: "bigint", nullable: true),
                    ReferencePrice = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    IndicativeClose = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    DepthJson = table.Column<string>(type: "text", nullable: true),
                    ReasonCode = table.Column<int>(type: "integer", nullable: true),
                    Raw = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dhan_cas_packets", x => new { x.Id, x.ReceivedUtc });
                });

            migrationBuilder.CreateIndex(
                name: "ix_dhan_cas_packets_session_security_time",
                table: "dhan_cas_packets",
                columns: new[] { "SessionDate", "SecurityId", "ReceivedUtc" });

            // A hypertable like option_history_bars and live_ticks. Ten minutes a
            // day of about 215 instruments: at one packet a second each, some
            // 130,000 rows a day, written once and then only read for research.
            //
            // Week-long chunks, compressed once a week old: segmented by
            // instrument and ordered by time, a compressed batch is one
            // instrument's auction in order, which is how it is read.
            //
            // No retention policy: the auction is recorded nowhere else, and
            // the raw bytes are what a re-parse would need.
            migrationBuilder.Sql(@"SELECT create_hypertable('dhan_cas_packets', 'ReceivedUtc', chunk_time_interval => INTERVAL '7 days', migrate_data => true);");
            migrationBuilder.Sql(@"
                ALTER TABLE dhan_cas_packets SET (
                    timescaledb.compress,
                    timescaledb.compress_segmentby = '""SecurityId""',
                    timescaledb.compress_orderby = '""ReceivedUtc"" DESC'
                );
            ");
            migrationBuilder.Sql(@"SELECT add_compression_policy('dhan_cas_packets', compress_after => INTERVAL '7 days');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping a hypertable removes its chunks and its compression policy with it.
            migrationBuilder.DropTable(
                name: "dhan_cas_packets");
        }
    }
}
