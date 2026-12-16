using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class ImportSorting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "TargetStorageId",
                table: "ImportItem",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SkippedDate",
                table: "BackupItem",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TargetStorageId",
                table: "ImportItem");

            migrationBuilder.DropColumn(
                name: "SkippedDate",
                table: "BackupItem");
        }
    }
}
