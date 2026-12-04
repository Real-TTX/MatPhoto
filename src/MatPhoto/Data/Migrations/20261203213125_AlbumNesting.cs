using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class AlbumNesting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Albums lie in albums by their paths. The albums below an album are one range of this index: in byte order ("C") every path below "a" lies
            // between "a/" and "a0" (AlbumService.Dated).
            migrationBuilder.CreateIndex(
                name: "IX_Album_StorageId_PathBytes",
                table: "Album",
                columns: new[] { "StorageId", "Path" })
                .Annotation("Relational:Collation", new[] { null, "C" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Album_StorageId_PathBytes",
                table: "Album");
        }
    }
}
