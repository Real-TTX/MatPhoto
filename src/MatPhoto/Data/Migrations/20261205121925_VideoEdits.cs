using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class VideoEdits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<short>(
                name: "StripState",
                table: "Media",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<string>(
                name: "VideoEdit",
                table: "Media",
                type: "text",
                nullable: true);

            migrationBuilder.Sql(MediaRevision(video: true));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(MediaRevision(video: false));

            migrationBuilder.DropColumn(
                name: "StripState",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "VideoEdit",
                table: "Media");
        }

        /// <summary>
        /// The function of the trigger <c>MediaRevision</c> (migrations AppApi, MediaRevisionDevelopHash, SidecarFailures, PeopleSidecars): the next revision for every
        /// change of what an app shows of a photo – with <paramref name="video"/> also when the edit of a video or its length changes (the apps show both).
        /// </summary>
        private static string MediaRevision(bool video)
        {
            var edit = video ? """ OR NEW."VideoEdit" IS DISTINCT FROM OLD."VideoEdit" OR NEW."DurationMs" IS DISTINCT FROM OLD."DurationMs" """ : " ";
            return $$"""
                CREATE OR REPLACE FUNCTION matphoto_media_revision() RETURNS trigger LANGUAGE plpgsql AS $$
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
                        OR NEW."Develop" IS DISTINCT FROM OLD."Develop"
                        OR NEW."DevelopHash" IS DISTINCT FROM OLD."DevelopHash"
                        OR (NEW."SidecarFailures" > 0) IS DISTINCT FROM (OLD."SidecarFailures" > 0)
                        OR NEW."FaceRegions" IS DISTINCT FROM OLD."FaceRegions"{{edit}}THEN
                        NEW."Revision" := nextval('"LibraryRevision"');
                    END IF;
                    RETURN NEW;
                END $$;
                """;
        }
    }
}
