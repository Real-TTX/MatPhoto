using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <summary>Step 4 on SigLIP 2: the model of an embedding (<c>Media.EmbeddingModel</c>), and every embedding of CLIP made again.</summary>
    public partial class ImageModelSiglip2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EmbeddingModel",
                table: "Media",
                type: "text",
                nullable: true);

            // the image model became SigLIP 2 (768 numbers): what CLIP saw is no use to it – every library with the model on looks at its photos again
            migrationBuilder.Sql("UPDATE \"Media\" SET \"ImageEmbedding\" = NULL, \"EmbeddingState\" = 0 WHERE \"ImageEmbedding\" IS NOT NULL OR \"EmbeddingState\" <> 0;");
            migrationBuilder.Sql("UPDATE \"ImportItem\" SET \"ImageEmbedding\" = NULL WHERE \"ImageEmbedding\" IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EmbeddingModel",
                table: "Media");
        }
    }
}
