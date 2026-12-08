using System;
using FluentMigrator;

namespace Jellyfin.Plugin.ImdbRatingsNg.Migrations;

/// <summary>
/// Allows episode zero in caches that already applied the original compact schema.
/// </summary>
[Migration(4, "Allow zero episode numbers from IMDb")]
public sealed class AllowZeroEpisodeNumber : ForwardOnlyMigration
{
    /// <inheritdoc />
    public override void Up()
    {
        Execute.WithConnection((connection, transaction) =>
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='Episodes'";
            var schema = command.ExecuteScalar() as string;
            if (schema?.Contains("CHECK (Episode > 0)", StringComparison.OrdinalIgnoreCase) != true)
            {
                return;
            }

            command.CommandText = """
                CREATE TABLE Episodes_migration (
                    ParentId INTEGER NOT NULL CHECK (ParentId > 0),
                    Season INTEGER NOT NULL CHECK (Season >= 0),
                    Episode INTEGER NOT NULL CHECK (Episode >= 0),
                    Id INTEGER NOT NULL CHECK (Id > 0),
                    PRIMARY KEY (ParentId, Season, Episode)) WITHOUT ROWID;
                INSERT INTO Episodes_migration SELECT ParentId, Season, Episode, Id FROM Episodes;
                DROP TABLE Episodes;
                ALTER TABLE Episodes_migration RENAME TO Episodes;
                """;
            command.ExecuteNonQuery();
        });
    }
}
