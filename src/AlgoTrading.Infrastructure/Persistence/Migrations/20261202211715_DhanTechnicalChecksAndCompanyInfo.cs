using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DhanTechnicalChecksAndCompanyInfo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dhan_company_info",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    WeekOf = table.Column<DateOnly>(type: "date", nullable: false),
                    TakenUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Symbol = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    SecurityId = table.Column<long>(type: "bigint", nullable: false),
                    MarketCapCr = table.Column<decimal>(type: "numeric(20,2)", precision: 20, scale: 2, nullable: true),
                    Sector = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Industry = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    DividendYield = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    Eps = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    EbitdaCr = table.Column<decimal>(type: "numeric(20,2)", precision: 20, scale: 2, nullable: true),
                    BookValue = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    High52Week = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    Low52Week = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    PeRatio = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    PbRatio = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    DebtToEquity = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    PeToSectorPe = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    Roe = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    Roce = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    ReportingPeriod = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PromoterHolding = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: true),
                    FiiHolding = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: true),
                    FiiHoldingChange = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: true),
                    DiiHolding = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: true),
                    DiiHoldingChange = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: true),
                    PublicHolding = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: true),
                    RawJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dhan_company_info", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "dhan_technical_checks",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CheckDay = table.Column<DateOnly>(type: "date", nullable: false),
                    CheckedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Symbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Timeframe = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: false),
                    Indicator = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Ours = table.Column<double>(type: "double precision", nullable: true),
                    Dhan = table.Column<double>(type: "double precision", nullable: true),
                    Difference = table.Column<double>(type: "double precision", nullable: true),
                    Tolerance = table.Column<double>(type: "double precision", nullable: true),
                    Within = table.Column<bool>(type: "boolean", nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Lag = table.Column<int>(type: "integer", nullable: true),
                    CandleUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CandlesRead = table.Column<int>(type: "integer", nullable: false),
                    CandleSource = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Note = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dhan_technical_checks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_dhan_company_info_Symbol_WeekOf",
                table: "dhan_company_info",
                columns: new[] { "Symbol", "WeekOf" });

            migrationBuilder.CreateIndex(
                name: "IX_dhan_company_info_WeekOf_Symbol",
                table: "dhan_company_info",
                columns: new[] { "WeekOf", "Symbol" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_dhan_technical_checks_CheckDay_Symbol_Timeframe_Indicator",
                table: "dhan_technical_checks",
                columns: new[] { "CheckDay", "Symbol", "Timeframe", "Indicator" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dhan_company_info");

            migrationBuilder.DropTable(
                name: "dhan_technical_checks");
        }
    }
}
