using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MutualFundTypeWorstYear : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "WorstYear",
                table: "mf_type_stats",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "WorstYearEnd",
                table: "mf_type_stats",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WorstYearFunds",
                table: "mf_type_stats",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateOnly>(
                name: "WorstYearStart",
                table: "mf_type_stats",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WorstYear",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "WorstYearEnd",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "WorstYearFunds",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "WorstYearStart",
                table: "mf_type_stats");
        }
    }
}
