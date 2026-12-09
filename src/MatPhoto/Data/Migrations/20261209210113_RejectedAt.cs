using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <summary>
    /// The rejected photos (docs/INBOX-RULES.md, step 1): <c>Media.RejectedAt</c> (the moment of a rejection, from the sidecar's <c>thixphoto:RejectedAt</c>; the
    /// scan reads every sidecar once more for it, <c>XmpSidecar.ReaderVersion</c> 5), <c>Storage.RejectedTrashDays</c> (the timer of a library, 0 = off), the
    /// index of the rejected photos per library, and the trigger of the revision also for the moment (the apps show it as <c>marks.rejectedAt</c>).
    /// </summary>
    public partial class RejectedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RejectedTrashDays",
                table: "Storage",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "RejectedAt",
                table: "Media",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Media_StorageId_RejectedAt",
                table: "Media",
                columns: new[] { "StorageId", "RejectedAt" },
                filter: "\"Flag\" = 2");

            migrationBuilder.Sql(MediaRevision(rejected: true));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(MediaRevision(rejected: false));

            migrationBuilder.DropIndex(
                name: "IX_Media_StorageId_RejectedAt",
                table: "Media");

            migrationBuilder.DropColumn(
                name: "RejectedTrashDays",
                table: "Storage");

            migrationBuilder.DropColumn(
                name: "RejectedAt",
                table: "Media");
        }

        /// <summary>
        /// The function of the trigger <c>MediaRevision</c> (migrations AppApi, MediaRevisionDevelopHash, SidecarFailures, PeopleSidecars, VideoEdits): the next
        /// revision for every change of what an app shows of a photo – with <paramref name="rejected"/> also when the moment of its rejection changes.
        /// </summary>
        private static string MediaRevision(bool rejected)
        {
            var moment = rejected ? """ OR NEW."RejectedAt" IS DISTINCT FROM OLD."RejectedAt" """ : " ";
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
                        OR NEW."FaceRegions" IS DISTINCT FROM OLD."FaceRegions"
                        OR NEW."VideoEdit" IS DISTINCT FROM OLD."VideoEdit" OR NEW."DurationMs" IS DISTINCT FROM OLD."DurationMs"{{moment}}THEN
                        NEW."Revision" := nextval('"LibraryRevision"');
                    END IF;
                    RETURN NEW;
                END $$;
                """;
        }
    }
}
