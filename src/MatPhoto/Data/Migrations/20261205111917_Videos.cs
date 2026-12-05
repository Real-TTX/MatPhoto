using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class Videos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "VideoCacheGb",
                table: "SystemSetting",
                type: "integer",
                nullable: false,
                defaultValue: 20);

            migrationBuilder.AddColumn<int>(
                name: "VideoPrepare",
                table: "SystemSetting",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "AudioCodec",
                table: "Media",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<float>(
                name: "FrameRate",
                table: "Media",
                type: "real",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PlayBytes",
                table: "Media",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlayCodecs",
                table: "Media",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlayError",
                table: "Media",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "PlayMode",
                table: "Media",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "PlayState",
                table: "Media",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<DateTime>(
                name: "PlayUsedDate",
                table: "Media",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Media_PlayState",
                table: "Media",
                column: "PlayState");

            // every video of before is probed by the worker (PlayMode Unknown): no scan of the library is needed
            migrationBuilder.Sql("""UPDATE "Media" SET "PlayState" = 1 WHERE "Type" = 2;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Media_PlayState",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "VideoCacheGb",
                table: "SystemSetting");

            migrationBuilder.DropColumn(
                name: "VideoPrepare",
                table: "SystemSetting");

            migrationBuilder.DropColumn(
                name: "AudioCodec",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "FrameRate",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "PlayBytes",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "PlayCodecs",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "PlayError",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "PlayMode",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "PlayState",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "PlayUsedDate",
                table: "Media");
        }
    }
}
