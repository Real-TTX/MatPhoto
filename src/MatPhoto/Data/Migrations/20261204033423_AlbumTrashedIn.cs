using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class AlbumTrashedIn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The album a record the trash of an album deleted lay in then: a move of an album takes along only what it trashed itself (AlbumService.MovePathsAsync).
            // Records deleted before have none and stay where they are, as every deleted record did before albums moved with their trash.
            migrationBuilder.AddColumn<long>(
                name: "TrashedInId",
                table: "Album",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TrashedInId",
                table: "Album");
        }
    }
}
