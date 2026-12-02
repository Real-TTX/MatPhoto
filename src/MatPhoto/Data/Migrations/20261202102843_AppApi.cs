using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class AppApi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateSequence(
                name: "LibraryRevision");

            migrationBuilder.AddColumn<string>(
                name: "Caption",
                table: "Media",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Copyright",
                table: "Media",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Creator",
                table: "Media",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Develop",
                table: "Media",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DevelopHash",
                table: "Media",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "Flag",
                table: "Media",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<string[]>(
                name: "Keywords",
                table: "Media",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<short>(
                name: "Label",
                table: "Media",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<short>(
                name: "Rating",
                table: "Media",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<long>(
                name: "Revision",
                table: "Media",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "SidecarModified",
                table: "Media",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SidecarSize",
                table: "Media",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "Media",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "Revision",
                table: "Collection",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "SmartFilter",
                table: "Collection",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "StorageId",
                table: "Collection",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "Uid",
                table: "Collection",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.AddColumn<long>(
                name: "Revision",
                table: "Album",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "AppToken",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    Client = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    DeviceName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    LastUsedDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastIpAddress = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    IsRevoked = table.Column<bool>(type: "boolean", nullable: false),
                    CreateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreateUserId = table.Column<long>(type: "bigint", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdateUserId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppToken", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AppToken_User_UserId",
                        column: x => x.UserId,
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DeviceLink",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DeviceCodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    UserCode = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    Client = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    DeviceName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    State = table.Column<short>(type: "smallint", nullable: false),
                    UserId = table.Column<long>(type: "bigint", nullable: true),
                    ExpiresDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AppTokenId = table.Column<long>(type: "bigint", nullable: true),
                    CreateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreateUserId = table.Column<long>(type: "bigint", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdateUserId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeviceLink", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TrashItem",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StorageId = table.Column<long>(type: "bigint", nullable: false),
                    MediaId = table.Column<long>(type: "bigint", nullable: true),
                    OriginalPath = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    TrashPath = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    FileName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    Type = table.Column<int>(type: "integer", nullable: false),
                    HasSidecar = table.Column<bool>(type: "boolean", nullable: false),
                    CreateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreateUserId = table.Column<long>(type: "bigint", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdateUserId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrashItem", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TrashItem_Storage_StorageId",
                        column: x => x.StorageId,
                        principalTable: "Storage",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Media_Rating",
                table: "Media",
                column: "Rating",
                filter: "\"Rating\" > 0");

            migrationBuilder.CreateIndex(
                name: "IX_Media_StorageId_Revision",
                table: "Media",
                columns: new[] { "StorageId", "Revision" });

            migrationBuilder.CreateIndex(
                name: "IX_Collection_StorageId_Revision",
                table: "Collection",
                columns: new[] { "StorageId", "Revision" });

            migrationBuilder.CreateIndex(
                name: "IX_Collection_Uid",
                table: "Collection",
                column: "Uid",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Album_StorageId_Revision",
                table: "Album",
                columns: new[] { "StorageId", "Revision" });

            migrationBuilder.CreateIndex(
                name: "IX_AppToken_TokenHash",
                table: "AppToken",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AppToken_UserId",
                table: "AppToken",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceLink_DeviceCodeHash",
                table: "DeviceLink",
                column: "DeviceCodeHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DeviceLink_UserCode",
                table: "DeviceLink",
                column: "UserCode");

            migrationBuilder.CreateIndex(
                name: "IX_TrashItem_MediaId",
                table: "TrashItem",
                column: "MediaId");

            migrationBuilder.CreateIndex(
                name: "IX_TrashItem_StorageId",
                table: "TrashItem",
                column: "StorageId");

            migrationBuilder.AddForeignKey(
                name: "FK_Collection_Storage_StorageId",
                table: "Collection",
                column: "StorageId",
                principalTable: "Storage",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            // The change feed of the API for apps: every change of a photo that an app shows (its place, its file, what was read from it, its marks and its
            // development), every new, moved, deleted or restored album and every change of a list takes the next number of one sequence. Triggers, so that
            // every way a row changes counts (the scan, ExecuteUpdate, an import), and a change an app does not see (faces, thumbnails) does not.
            migrationBuilder.Sql("""
                CREATE FUNCTION matphoto_media_revision() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        NEW."Revision" := nextval('"LibraryRevision"');
                    ELSIF NEW."Path" IS DISTINCT FROM OLD."Path"
                        OR NEW."FileName" IS DISTINCT FROM OLD."FileName"
                        OR NEW."AlbumId" IS DISTINCT FROM OLD."AlbumId"
                        OR (NEW."UpdateState" = 0) IS DISTINCT FROM (OLD."UpdateState" = 0)
                        OR NEW."Size" IS DISTINCT FROM OLD."Size"
                        OR NEW."FileModified" IS DISTINCT FROM OLD."FileModified"
                        OR NEW."ContentHash" IS DISTINCT FROM OLD."ContentHash"
                        OR NEW."Width" IS DISTINCT FROM OLD."Width"
                        OR NEW."Height" IS DISTINCT FROM OLD."Height"
                        OR NEW."TakenDate" IS DISTINCT FROM OLD."TakenDate"
                        OR NEW."SortDate" IS DISTINCT FROM OLD."SortDate"
                        OR NEW."Type" IS DISTINCT FROM OLD."Type"
                        OR NEW."Traits" IS DISTINCT FROM OLD."Traits"
                        OR NEW."CameraMake" IS DISTINCT FROM OLD."CameraMake"
                        OR NEW."CameraModel" IS DISTINCT FROM OLD."CameraModel"
                        OR NEW."LensModel" IS DISTINCT FROM OLD."LensModel"
                        OR NEW."FNumber" IS DISTINCT FROM OLD."FNumber"
                        OR NEW."ExposureTime" IS DISTINCT FROM OLD."ExposureTime"
                        OR NEW."Iso" IS DISTINCT FROM OLD."Iso"
                        OR NEW."FocalLength" IS DISTINCT FROM OLD."FocalLength"
                        OR NEW."Latitude" IS DISTINCT FROM OLD."Latitude"
                        OR NEW."Longitude" IS DISTINCT FROM OLD."Longitude"
                        OR NEW."Rating" IS DISTINCT FROM OLD."Rating"
                        OR NEW."Flag" IS DISTINCT FROM OLD."Flag"
                        OR NEW."Label" IS DISTINCT FROM OLD."Label"
                        OR NEW."Keywords" IS DISTINCT FROM OLD."Keywords"
                        OR NEW."Title" IS DISTINCT FROM OLD."Title"
                        OR NEW."Caption" IS DISTINCT FROM OLD."Caption"
                        OR NEW."Creator" IS DISTINCT FROM OLD."Creator"
                        OR NEW."Copyright" IS DISTINCT FROM OLD."Copyright"
                        OR NEW."Develop" IS DISTINCT FROM OLD."Develop" THEN
                        NEW."Revision" := nextval('"LibraryRevision"');
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE TRIGGER "MediaRevision" BEFORE INSERT OR UPDATE ON "Media" FOR EACH ROW EXECUTE FUNCTION matphoto_media_revision();

                CREATE FUNCTION matphoto_album_revision() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        NEW."Revision" := nextval('"LibraryRevision"');
                    ELSIF NEW."Path" IS DISTINCT FROM OLD."Path" OR (NEW."UpdateState" = 0) IS DISTINCT FROM (OLD."UpdateState" = 0) THEN
                        NEW."Revision" := nextval('"LibraryRevision"');
                    END IF;
                    RETURN NEW;
                END $$;

                CREATE TRIGGER "AlbumRevision" BEFORE INSERT OR UPDATE ON "Album" FOR EACH ROW EXECUTE FUNCTION matphoto_album_revision();

                CREATE FUNCTION matphoto_collection_revision() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    NEW."Revision" := nextval('"LibraryRevision"');
                    RETURN NEW;
                END $$;

                CREATE TRIGGER "CollectionRevision" BEFORE INSERT OR UPDATE ON "Collection" FOR EACH ROW EXECUTE FUNCTION matphoto_collection_revision();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS "MediaRevision" ON "Media";
                DROP TRIGGER IF EXISTS "AlbumRevision" ON "Album";
                DROP TRIGGER IF EXISTS "CollectionRevision" ON "Collection";
                DROP FUNCTION IF EXISTS matphoto_media_revision();
                DROP FUNCTION IF EXISTS matphoto_album_revision();
                DROP FUNCTION IF EXISTS matphoto_collection_revision();
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_Collection_Storage_StorageId",
                table: "Collection");

            migrationBuilder.DropTable(
                name: "AppToken");

            migrationBuilder.DropTable(
                name: "DeviceLink");

            migrationBuilder.DropTable(
                name: "TrashItem");

            migrationBuilder.DropIndex(
                name: "IX_Media_Rating",
                table: "Media");

            migrationBuilder.DropIndex(
                name: "IX_Media_StorageId_Revision",
                table: "Media");

            migrationBuilder.DropIndex(
                name: "IX_Collection_StorageId_Revision",
                table: "Collection");

            migrationBuilder.DropIndex(
                name: "IX_Collection_Uid",
                table: "Collection");

            migrationBuilder.DropIndex(
                name: "IX_Album_StorageId_Revision",
                table: "Album");

            migrationBuilder.DropColumn(
                name: "Caption",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Copyright",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Creator",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Develop",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "DevelopHash",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Flag",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Keywords",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Label",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Rating",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Revision",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "SidecarModified",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "SidecarSize",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Title",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "Revision",
                table: "Collection");

            migrationBuilder.DropColumn(
                name: "SmartFilter",
                table: "Collection");

            migrationBuilder.DropColumn(
                name: "StorageId",
                table: "Collection");

            migrationBuilder.DropColumn(
                name: "Uid",
                table: "Collection");

            migrationBuilder.DropColumn(
                name: "Revision",
                table: "Album");

            migrationBuilder.DropSequence(
                name: "LibraryRevision");
        }
    }
}
