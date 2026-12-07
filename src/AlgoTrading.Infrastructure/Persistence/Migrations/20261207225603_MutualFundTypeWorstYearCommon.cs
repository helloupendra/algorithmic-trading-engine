using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MutualFundTypeWorstYearCommon : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "WorstYearCommonFunds",
                table: "mf_type_stats",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateOnly>(
                name: "WorstYearCommonMonth",
                table: "mf_type_stats",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WorstYearCommonFunds",
                table: "mf_type_stats");

            migrationBuilder.DropColumn(
                name: "WorstYearCommonMonth",
                table: "mf_type_stats");
        }
    }
}
