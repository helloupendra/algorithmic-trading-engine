using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MutualFundTypeStats : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "mf_type_stats",
                columns: table => new
                {
                    TypeId = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    AsOfDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Funds = table.Column<int>(type: "integer", nullable: false),
                    Median1y = table.Column<double>(type: "double precision", nullable: true),
                    Funds1y = table.Column<int>(type: "integer", nullable: false),
                    Median3y = table.Column<double>(type: "double precision", nullable: true),
                    Funds3y = table.Column<int>(type: "integer", nullable: false),
                    Median5y = table.Column<double>(type: "double precision", nullable: true),
                    Funds5y = table.Column<int>(type: "integer", nullable: false),
                    Median10y = table.Column<double>(type: "double precision", nullable: true),
                    Funds10y = table.Column<int>(type: "integer", nullable: false),
                    Quartile1_5y = table.Column<double>(type: "double precision", nullable: true),
                    Quartile3_5y = table.Column<double>(type: "double precision", nullable: true),
                    MedianVolatility = table.Column<double>(type: "double precision", nullable: true),
                    WorstFall = table.Column<double>(type: "double precision", nullable: true),
                    WorstFallFunds = table.Column<int>(type: "integer", nullable: false),
                    WorstFallFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    WorstFallAliveBefore = table.Column<DateOnly>(type: "date", nullable: false),
                    ComputedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mf_type_stats", x => x.TypeId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "mf_type_stats");
        }
    }
}
