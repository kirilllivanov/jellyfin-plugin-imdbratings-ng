using System;
using System.Globalization;
using FluentMigrator;

namespace Jellyfin.Plugin.ImdbRatingsNg.Migrations;

/// <summary>
/// Separates dataset metadata from the migration journal and persists accurate row counts.
/// </summary>
[Migration(3, "Persist dataset counts and replace the legacy schema marker")]
public sealed class PersistedCounts : ForwardOnlyMigration
{
    /// <inheritdoc />
    public override void Up()
    {
        bool hasSchemaVersion = Schema.Table("CacheMetadata").Column("SchemaVersion").Exists();
        if (hasSchemaVersion)
        {
            Execute.WithConnection((connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "SELECT COALESCE(MAX(SchemaVersion), 0) FROM CacheMetadata";
                if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 2)
                {
                    throw new NotSupportedException("The IMDb database was created by a newer plugin. Downgrading its schema is unsupported.");
                }
            });
        }

        if (!Schema.Table("CacheMetadata").Column("RatingsCount").Exists())
        {
            Execute.Sql("ALTER TABLE CacheMetadata ADD COLUMN RatingsCount INTEGER NOT NULL DEFAULT 0 CHECK (RatingsCount >= 0);");
        }

        if (!Schema.Table("CacheMetadata").Column("EpisodesCount").Exists())
        {
            Execute.Sql("ALTER TABLE CacheMetadata ADD COLUMN EpisodesCount INTEGER NOT NULL DEFAULT 0 CHECK (EpisodesCount >= 0);");
        }

        if (hasSchemaVersion)
        {
            Execute.Sql("ALTER TABLE CacheMetadata DROP COLUMN SchemaVersion;");
        }

        Execute.Sql("UPDATE CacheMetadata SET RatingsCount = (SELECT COUNT(*) FROM Ratings), EpisodesCount = (SELECT COUNT(*) FROM Episodes);");
    }
}
