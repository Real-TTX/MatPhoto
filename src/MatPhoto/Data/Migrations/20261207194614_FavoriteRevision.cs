using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPhoto.Data.Migrations
{
    /// <inheritdoc />
    public partial class FavoriteRevision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The heart of an account comes to its apps through the change feed (every Media of the API carries "favorite"): a favourite set or taken away – by the web,
            // by an app, any way a row of MediaFavorite comes or goes – gives its photo the next revision. The trigger of Media keeps the revision a statement sets
            // when nothing else of the row changes; a photo deleted for good (its favourites go with it) is not found and nothing happens. Other accounts get the
            // photo in their feed too, with their own heart.
            migrationBuilder.Sql("""
                CREATE FUNCTION matphoto_favorite_revision() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    UPDATE "Media" SET "Revision" = nextval('"LibraryRevision"')
                        WHERE "Id" = CASE WHEN TG_OP = 'DELETE' THEN OLD."MediaId" ELSE NEW."MediaId" END;
                    RETURN NULL;
                END $$;

                CREATE TRIGGER "FavoriteRevision" AFTER INSERT OR DELETE ON "MediaFavorite" FOR EACH ROW EXECUTE FUNCTION matphoto_favorite_revision();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS "FavoriteRevision" ON "MediaFavorite";
                DROP FUNCTION IF EXISTS matphoto_favorite_revision();
                """);
        }
    }
}
