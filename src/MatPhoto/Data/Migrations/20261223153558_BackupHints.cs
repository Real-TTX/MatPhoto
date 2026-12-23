using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class BackupHints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Albums",
                table: "BackupItem",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Favorite",
                table: "BackupItem",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Albums",
                table: "BackupItem");

            migrationBuilder.DropColumn(
                name: "Favorite",
                table: "BackupItem");
        }
    }
}
