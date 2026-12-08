using FluentMigrator;

namespace Jellyfin.Plugin.ImdbRatingsNg.Migrations;

/// <summary>
/// Adopts existing cache tables and creates the missing parts of the initial schema.
/// </summary>
[Migration(1, "Initial IMDb cache schema")]
public sealed class InitialSchema : ForwardOnlyMigration
{
    /// <inheritdoc />
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE IF NOT EXISTS Ratings (Id INTEGER PRIMARY KEY, Rating REAL);
            CREATE TABLE IF NOT EXISTS Episodes (
                ParentId INTEGER, Season INTEGER, Episode INTEGER, Id INTEGER,
                PRIMARY KEY (ParentId, Season, Episode)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS CacheMetadata (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                UpdatedUtc TEXT NOT NULL,
                Settings TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS LibraryStats (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                LastScanUtc TEXT,
                EpisodesTotal INTEGER,
                EpisodesMissingId INTEGER,
                EpisodesResolved INTEGER);
            """);
    }
}
