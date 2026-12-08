using FluentMigrator;

namespace Jellyfin.Plugin.ImdbRatingsNg.Migrations;

/// <summary>
/// Preserves cache counts independently of an unknown dataset download timestamp.
/// </summary>
[Migration(5, "Backfill counts for caches without download metadata")]
public sealed class BackfillCacheCounts : ForwardOnlyMigration
{
    /// <inheritdoc />
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE CacheMetadata_migration (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                UpdatedUtc TEXT,
                Settings TEXT NOT NULL,
                RatingsCount INTEGER NOT NULL DEFAULT 0 CHECK (RatingsCount >= 0),
                EpisodesCount INTEGER NOT NULL DEFAULT 0 CHECK (EpisodesCount >= 0));
            INSERT INTO CacheMetadata_migration
                SELECT Id, NULLIF(UpdatedUtc, ''), Settings, RatingsCount, EpisodesCount FROM CacheMetadata;
            INSERT INTO CacheMetadata_migration (Id, UpdatedUtc, Settings, RatingsCount, EpisodesCount)
                SELECT 1, NULL, '', (SELECT COUNT(*) FROM Ratings), (SELECT COUNT(*) FROM Episodes)
                WHERE NOT EXISTS (SELECT 1 FROM CacheMetadata_migration WHERE Id = 1)
                    AND EXISTS (SELECT 1 FROM Ratings);
            DROP TABLE CacheMetadata;
            ALTER TABLE CacheMetadata_migration RENAME TO CacheMetadata;
            """);
    }
}
