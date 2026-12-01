using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DhanNewsAndMovers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dhan_market_movers",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SnapshotUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FetchedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Query = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Category = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    RequestExpiry = table.Column<DateOnly>(type: "date", nullable: true),
                    Rank = table.Column<int>(type: "integer", nullable: false),
                    SecurityId = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ExchangeSegment = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TradingSymbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Instrument = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Expiry = table.Column<DateOnly>(type: "date", nullable: true),
                    StrikePrice = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    TickSize = table.Column<decimal>(type: "numeric(10,4)", precision: 10, scale: 4, nullable: true),
                    LotSize = table.Column<int>(type: "integer", nullable: true),
                    Ltp = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    Change = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    ChangePercent = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    Volume = table.Column<long>(type: "bigint", nullable: true),
                    TradedValue = table.Column<decimal>(type: "numeric(24,2)", precision: 24, scale: 2, nullable: true),
                    UnderlyingSecurityId = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    UnderlyingLtp = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    PremiumDiscount = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    PremiumDiscountPercent = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    OpenInterest = table.Column<long>(type: "bigint", nullable: true),
                    OpenInterestChange = table.Column<long>(type: "bigint", nullable: true),
                    OpenInterestChangePercent = table.Column<decimal>(type: "numeric(14,4)", precision: 14, scale: 4, nullable: true),
                    PutCallRatio = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dhan_market_movers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "dhan_news_items",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FirstSeenUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublishedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PublishedText = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Summary = table.Column<string>(type: "text", nullable: false),
                    Sentiment = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Category = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    SubCategory = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    StockName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Isin = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    NseSecurityId = table.Column<int>(type: "integer", nullable: true),
                    BseScripCode = table.Column<int>(type: "integer", nullable: true),
                    Symbol = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    DisplaySymbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DedupKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dhan_news_items", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_dhan_market_movers_SnapshotUtc_Query_Rank",
                table: "dhan_market_movers",
                columns: new[] { "SnapshotUtc", "Query", "Rank" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_dhan_news_items_DedupKey",
                table: "dhan_news_items",
                column: "DedupKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_dhan_news_items_FirstSeenUtc",
                table: "dhan_news_items",
                column: "FirstSeenUtc");

            migrationBuilder.CreateIndex(
                name: "IX_dhan_news_items_Symbol_FirstSeenUtc",
                table: "dhan_news_items",
                columns: new[] { "Symbol", "FirstSeenUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dhan_market_movers");

            migrationBuilder.DropTable(
                name: "dhan_news_items");
        }
    }
}
