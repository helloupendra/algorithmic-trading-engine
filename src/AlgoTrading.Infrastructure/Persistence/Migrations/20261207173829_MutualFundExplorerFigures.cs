using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MutualFundExplorerFigures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Peers10y",
                table: "mf_scheme_stats",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Rank10y",
                table: "mf_scheme_stats",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Return10y",
                table: "mf_scheme_stats",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "TerDate",
                table: "mf_scheme_stats",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "TerPct",
                table: "mf_scheme_stats",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Volatility",
                table: "mf_scheme_stats",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VolatilityYears",
                table: "mf_scheme_stats",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Peers10y",
                table: "mf_scheme_stats");

            migrationBuilder.DropColumn(
                name: "Rank10y",
                table: "mf_scheme_stats");

            migrationBuilder.DropColumn(
                name: "Return10y",
                table: "mf_scheme_stats");

            migrationBuilder.DropColumn(
                name: "TerDate",
                table: "mf_scheme_stats");

            migrationBuilder.DropColumn(
                name: "TerPct",
                table: "mf_scheme_stats");

            migrationBuilder.DropColumn(
                name: "Volatility",
                table: "mf_scheme_stats");

            migrationBuilder.DropColumn(
                name: "VolatilityYears",
                table: "mf_scheme_stats");
        }
    }
}
