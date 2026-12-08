using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class FaceQuality : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FaceGrouping",
                table: "SystemSetting",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<float>(
                name: "AlignError",
                table: "Face",
                type: "real",
                nullable: true);

            // the faces of before get their align error: their photos are looked at once more (a face found where one was keeps its person); then the worker
            // groups the people nobody decided about anew (SystemSetting.FaceGrouping below FaceGrouping.Revision)
            migrationBuilder.Sql("""UPDATE "Media" SET "FaceState" = 0 WHERE "Id" IN (SELECT DISTINCT "MediaId" FROM "Face")""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FaceGrouping",
                table: "SystemSetting");

            migrationBuilder.DropColumn(
                name: "AlignError",
                table: "Face");
        }
    }
}
