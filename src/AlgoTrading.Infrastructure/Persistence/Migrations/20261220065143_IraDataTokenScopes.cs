using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlgoTrading.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IraDataTokenScopes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The tokens made before scopes (Ira's server's) keep opening what they opened: all three scopes.
            migrationBuilder.AddColumn<string>(
                name: "Scopes",
                table: "ira_data_tokens",
                type: "character varying(60)",
                maxLength: 60,
                nullable: false,
                defaultValue: "desk,market,server");

            // From here on a token's scopes are written when it is made; a row written without them opens nothing.
            migrationBuilder.Sql("""ALTER TABLE ira_data_tokens ALTER COLUMN "Scopes" DROP DEFAULT;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Scopes",
                table: "ira_data_tokens");
        }
    }
}
