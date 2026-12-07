using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MutualFundTypeTypicalFall : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "Quartile1_10y",
                table: "mf_type_stats",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Quartile3_10y",
                table: "mf_type_stats",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "TypicalFall",
                table: "mf_type_stats",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "TypicalFallPeak",
                table: "mf_type_stats",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "TypicalFallRecovered",
                table: "mf_type_stats",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TypicalFallScheme",
                table: "mf_type_stats",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "TypicalFallTrough",
                table: "mf_type_stats",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Quartile1_10y",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "Quartile3_10y",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "TypicalFall",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "TypicalFallPeak",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "TypicalFallRecovered",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "TypicalFallScheme",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "TypicalFallTrough",
                table: "mf_type_stats");
        }
    }
}
