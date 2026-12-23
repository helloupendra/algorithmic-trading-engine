using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <summary>The SL order at the broker, on the live ledger. Only adds empty columns.</summary>
    public partial class LiveSlOrder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(name: "SlLimit", table: "live_positions", type: "numeric(18,4)", precision: 18, scale: 4, nullable: true);
            migrationBuilder.AddColumn<string>(name: "SlOrderId", table: "live_positions", type: "character varying(200)", maxLength: 200, nullable: true);
            migrationBuilder.AddColumn<int>(name: "SlQuantity", table: "live_positions", type: "integer", nullable: true);
            migrationBuilder.AddColumn<DateTime>(name: "SlSentUtc", table: "live_positions", type: "timestamp with time zone", nullable: true);
            migrationBuilder.AddColumn<string>(name: "SlTag", table: "live_positions", type: "character varying(40)", maxLength: 40, nullable: true);
            migrationBuilder.AddColumn<decimal>(name: "SlTrigger", table: "live_positions", type: "numeric(18,4)", precision: 18, scale: 4, nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "SlLimit", table: "live_positions");
            migrationBuilder.DropColumn(name: "SlOrderId", table: "live_positions");
            migrationBuilder.DropColumn(name: "SlQuantity", table: "live_positions");
            migrationBuilder.DropColumn(name: "SlSentUtc", table: "live_positions");
            migrationBuilder.DropColumn(name: "SlTag", table: "live_positions");
            migrationBuilder.DropColumn(name: "SlTrigger", table: "live_positions");
        }
    }
}
