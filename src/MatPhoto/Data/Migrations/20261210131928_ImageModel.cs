using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class ImageModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ImageModel",
                table: "Storage",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<short>(
                name: "EmbeddingState",
                table: "Media",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<float[]>(
                name: "ImageEmbedding",
                table: "Media",
                type: "real[]",
                nullable: true);

            migrationBuilder.AddColumn<float[]>(
                name: "ImageEmbedding",
                table: "ImportItem",
                type: "real[]",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ImageModel",
                table: "Storage");

            migrationBuilder.DropColumn(
                name: "EmbeddingState",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "ImageEmbedding",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "ImageEmbedding",
                table: "ImportItem");
        }
    }
}
