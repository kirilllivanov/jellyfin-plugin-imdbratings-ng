using FluentMigrator;

namespace Jellyfin.Plugin.ImdbRatingsNg.Migrations;

/// <summary>
/// Converts legacy floating point ratings and validates episode coordinates without downloading datasets.
/// </summary>
[Migration(2, "Compact IMDb ratings and validate episode coordinates")]
public sealed class CompactRatings : ForwardOnlyMigration
{
    /// <inheritdoc />
    public override void Up()
    {
        if (Schema.Table("Ratings").Column("RatingTenths").Exists())
        {
            // Databases created by the previous plugin already have the compact tables.
            return;
        }

        Execute.Sql("""
            CREATE TABLE Ratings_migration (
                Id INTEGER PRIMARY KEY CHECK (Id > 0),
                RatingTenths INTEGER NOT NULL
                    CHECK (typeof(RatingTenths) = 'integer' AND RatingTenths BETWEEN 10 AND 100));
            INSERT INTO Ratings_migration (Id, RatingTenths)
                SELECT Id, CAST(ROUND(Rating * 10) AS INTEGER) FROM Ratings;
            CREATE TABLE Episodes_migration (
                ParentId INTEGER NOT NULL CHECK (ParentId > 0),
                Season INTEGER NOT NULL CHECK (Season >= 0),
                Episode INTEGER NOT NULL CHECK (Episode >= 0),
                Id INTEGER NOT NULL CHECK (Id > 0),
                PRIMARY KEY (ParentId, Season, Episode)) WITHOUT ROWID;
            INSERT INTO Episodes_migration SELECT ParentId, Season, Episode, Id FROM Episodes;
            DROP TABLE Ratings;
            DROP TABLE Episodes;
            ALTER TABLE Ratings_migration RENAME TO Ratings;
            ALTER TABLE Episodes_migration RENAME TO Episodes;
            """);
    }
}
