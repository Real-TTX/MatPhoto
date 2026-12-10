using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class InboxRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InboxRules",
                table: "Storage",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DiscardedCount",
                table: "ImportSession",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "InboxRules",
                table: "ImportSession",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RejectedCount",
                table: "ImportSession",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<short>(
                name: "Fate",
                table: "ImportItem",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RuleDismissed",
                table: "ImportItem",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "RuleIndex",
                table: "ImportItem",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "Fate",
                table: "ImportGroup",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InboxRules",
                table: "Storage");

            migrationBuilder.DropColumn(
                name: "DiscardedCount",
                table: "ImportSession");

            migrationBuilder.DropColumn(
                name: "InboxRules",
                table: "ImportSession");

            migrationBuilder.DropColumn(
                name: "RejectedCount",
                table: "ImportSession");

            migrationBuilder.DropColumn(
                name: "Fate",
                table: "ImportItem");

            migrationBuilder.DropColumn(
                name: "RuleDismissed",
                table: "ImportItem");

            migrationBuilder.DropColumn(
                name: "RuleIndex",
                table: "ImportItem");

            migrationBuilder.DropColumn(
                name: "Fate",
                table: "ImportGroup");
        }
    }
}
