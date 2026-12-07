using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class DeviceBackup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ImportPath",
                table: "Storage",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            // the import folder "Imports" for every library that is not read-only – not where albums lie in a folder of that name already or the default folder
            // of the imports of the installation is that folder (they would be gone from the library after the next scan: the administrator chooses there)
            migrationBuilder.Sql("""
                UPDATE "Storage" s SET "ImportPath" = 'Imports'
                WHERE s."IsLibrary" AND NOT s."IsReadOnly"
                  AND NOT EXISTS (SELECT 1 FROM "Album" a WHERE a."StorageId" = s."Id" AND a."UpdateState" <> 0
                                  AND (lower(a."Path") = 'imports' OR lower(a."Path") LIKE 'imports/%'))
                  AND NOT EXISTS (SELECT 1 FROM "SystemSetting" x WHERE x."ImportStorageId" = s."Id"
                                  AND (lower(trim(both '/' from x."ImportFolder")) = 'imports' OR lower(trim(both '/' from x."ImportFolder")) LIKE 'imports/%'));
                """);

            migrationBuilder.AddColumn<bool>(
                name: "Automatic",
                table: "ImportSession",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "Inbox",
                table: "ImportSession",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "Device",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    App = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    LibraryId = table.Column<long>(type: "bigint", nullable: true),
                    Selection = table.Column<string>(type: "character varying(16000)", maxLength: 16000, nullable: true),
                    AutoSort = table.Column<bool>(type: "boolean", nullable: false),
                    LastBackupDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AutoSortDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AppTokenId = table.Column<long>(type: "bigint", nullable: true),
                    CreateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreateUserId = table.Column<long>(type: "bigint", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdateUserId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Device", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Device_Storage_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "Storage",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Device_User_UserId",
                        column: x => x.UserId,
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "BackupItem",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DeviceId = table.Column<long>(type: "bigint", nullable: false),
                    Asset = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Resource = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    StorageId = table.Column<long>(type: "bigint", nullable: true),
                    Path = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    FileName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    TakenDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<short>(type: "smallint", nullable: false),
                    MediaId = table.Column<long>(type: "bigint", nullable: true),
                    CreateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreateUserId = table.Column<long>(type: "bigint", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdateUserId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupItem", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupItem_Device_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Device",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ImportFolder",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StorageId = table.Column<long>(type: "bigint", nullable: false),
                    Path = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    DeviceId = table.Column<long>(type: "bigint", nullable: true),
                    Day = table.Column<DateOnly>(type: "date", nullable: true),
                    Imported = table.Column<bool>(type: "boolean", nullable: false),
                    CreateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreateUserId = table.Column<long>(type: "bigint", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdateUserId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImportFolder", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ImportFolder_Device_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Device",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_ImportFolder_Storage_StorageId",
                        column: x => x.StorageId,
                        principalTable: "Storage",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ImportFolder_User_UserId",
                        column: x => x.UserId,
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BackupItem_ContentHash",
                table: "BackupItem",
                column: "ContentHash");

            migrationBuilder.CreateIndex(
                name: "IX_BackupItem_DeviceId_Asset_Resource",
                table: "BackupItem",
                columns: new[] { "DeviceId", "Asset", "Resource" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupItem_DeviceId_State",
                table: "BackupItem",
                columns: new[] { "DeviceId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupItem_StorageId_Path",
                table: "BackupItem",
                columns: new[] { "StorageId", "Path" });

            migrationBuilder.CreateIndex(
                name: "IX_Device_LibraryId",
                table: "Device",
                column: "LibraryId");

            migrationBuilder.CreateIndex(
                name: "IX_Device_UserId_Key",
                table: "Device",
                columns: new[] { "UserId", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ImportFolder_DeviceId",
                table: "ImportFolder",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_ImportFolder_StorageId_Path",
                table: "ImportFolder",
                columns: new[] { "StorageId", "Path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ImportFolder_UserId",
                table: "ImportFolder",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BackupItem");

            migrationBuilder.DropTable(
                name: "ImportFolder");

            migrationBuilder.DropTable(
                name: "Device");

            migrationBuilder.DropColumn(
                name: "ImportPath",
                table: "Storage");

            migrationBuilder.DropColumn(
                name: "Automatic",
                table: "ImportSession");

            migrationBuilder.DropColumn(
                name: "Inbox",
                table: "ImportSession");
        }
    }
}
