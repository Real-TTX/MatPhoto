using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class SidecarReader : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 0 for every record: the next scan reads every sidecar again (XmpSidecar.ReaderVersion 2 reads texture, grain, noise reduction, split toning and
            // ThixPhoto's own tools, which the records of unchanged sidecars do not have yet)
            migrationBuilder.AddColumn<int>(
                name: "SidecarReader",
                table: "Media",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SidecarReader",
                table: "Media");
        }
    }
}
