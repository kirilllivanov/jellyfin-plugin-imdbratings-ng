using Jellyfin.Plugin.ImdbRatingsNg;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.ImbdRatingsNg.Test;

public sealed class SchemaMigrationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"imdb_migration_{Guid.NewGuid():N}");
    private CancellationToken Token => TestContext.Current.CancellationToken;
    private string DatabasePath => Path.Combine(_directory, "ratings.db");

    public SchemaMigrationTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        await connection.OpenAsync(Token);
        return connection;
    }

    private async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private async Task<object?> ScalarAsync(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Token);
    }

    private Task CreateLegacySchemaAsync(SqliteConnection connection) => ExecuteAsync(connection, """
        CREATE TABLE Ratings (Id INTEGER PRIMARY KEY, Rating REAL);
        INSERT INTO Ratings VALUES (1, 9.300000190734863), (2, 8.699999809265137);
        CREATE TABLE Episodes (
            ParentId INTEGER, Season INTEGER, Episode INTEGER, Id INTEGER,
            PRIMARY KEY (ParentId, Season, Episode)) WITHOUT ROWID;
        INSERT INTO Episodes VALUES (10, 0, 1, 1), (10, 1, 1, 99);
        CREATE TABLE CacheMetadata (Id INTEGER PRIMARY KEY CHECK(Id=1), UpdatedUtc TEXT NOT NULL, Settings TEXT NOT NULL);
        INSERT INTO CacheMetadata VALUES (1, '2026-12-01T12:34:56Z', 'preserved mirror settings');
        CREATE TABLE LibraryStats (Id INTEGER PRIMARY KEY, LastScanUtc TEXT, EpisodesTotal INTEGER, EpisodesMissingId INTEGER, EpisodesResolved INTEGER);
        INSERT INTO LibraryStats VALUES (1, '2026-12-02T12:34:56Z', 100, 30, 25);
        """);

    [Fact]
    public async Task EmptyDatabaseIsInitializedAndMigrationsRunOnlyOnce()
    {
        using var connection = await OpenAsync();
        Assert.True(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(5L, await ScalarAsync(connection, "SELECT COUNT(*) FROM VersionInfo"));
        Assert.Equal("1,2,3,4,5", await ScalarAsync(connection, "SELECT group_concat(Version, ',') FROM (SELECT Version FROM VersionInfo ORDER BY Version)"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM Ratings"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM CacheMetadata"));
        var history = await ScalarAsync(connection, "SELECT group_concat(AppliedOn, ',') FROM VersionInfo");
        Assert.False(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(history, await ScalarAsync(connection, "SELECT group_concat(AppliedOn, ',') FROM VersionInfo"));
    }

    [Fact]
    public async Task LegacyMigrationPreservesRatingsMappingsMetadataAndStatistics()
    {
        using var connection = await OpenAsync();
        await CreateLegacySchemaAsync(connection);
        Assert.True(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal("93,87", await ScalarAsync(connection, "SELECT group_concat(RatingTenths, ',') FROM (SELECT RatingTenths FROM Ratings ORDER BY Id)"));
        Assert.Equal(99L, await ScalarAsync(connection, "SELECT Id FROM Episodes WHERE ParentId=10 AND Season=1 AND Episode=1"));
        Assert.Equal("2026-12-01T12:34:56Z", await ScalarAsync(connection, "SELECT UpdatedUtc FROM CacheMetadata"));
        Assert.Equal("preserved mirror settings", await ScalarAsync(connection, "SELECT Settings FROM CacheMetadata"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT RatingsCount FROM CacheMetadata"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT EpisodesCount FROM CacheMetadata"));
        Assert.Equal("2026-12-02T12:34:56Z", await ScalarAsync(connection, "SELECT LastScanUtc FROM LibraryStats"));
        Assert.Equal(25L, await ScalarAsync(connection, "SELECT EpisodesResolved FROM LibraryStats"));
        Assert.Equal("ok", await ScalarAsync(connection, "PRAGMA integrity_check"));
    }

    [Fact]
    public async Task CompactDatabaseAdoptsHistoryWithoutRebuildingDatasetTables()
    {
        using var connection = await OpenAsync();
        using var ratings = new StringReader("tconst\taverageRating\tnumVotes\ntt0000001\t8.7\t100\n");
        await IMDbRatingsManager.ImportRatingsAsync(connection, ratings, Token);
        using var episodes = new StringReader("tconst\tparentTconst\tseasonNumber\tepisodeNumber\ntt0000001\ttt0000010\t1\t1\n");
        await IMDbRatingsManager.ImportEpisodesAsync(connection, episodes, Token);
        await ExecuteAsync(connection, """
            CREATE TABLE CacheMetadata (Id INTEGER PRIMARY KEY, UpdatedUtc TEXT NOT NULL, Settings TEXT NOT NULL,
                SchemaVersion INTEGER NOT NULL, RatingsCount INTEGER NOT NULL, EpisodesCount INTEGER NOT NULL);
            INSERT INTO CacheMetadata VALUES(1,'2026-12-01T12:34:56Z','settings',2,0,0);
            """);
        var rootPages = await ScalarAsync(connection, "SELECT group_concat(rootpage, ',') FROM sqlite_master WHERE name IN ('Ratings','Episodes')");
        Assert.True(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(rootPages, await ScalarAsync(connection, "SELECT group_concat(rootpage, ',') FROM sqlite_master WHERE name IN ('Ratings','Episodes')"));
        Assert.Equal(87L, await ScalarAsync(connection, "SELECT RatingTenths FROM Ratings"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT RatingsCount FROM CacheMetadata"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT EpisodesCount FROM CacheMetadata"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('CacheMetadata') WHERE name='SchemaVersion'"));
    }

    [Fact]
    public async Task FailedMigrationRollsBackSchemaDataAndHistoryAndCanRetry()
    {
        using var connection = await OpenAsync();
        await CreateLegacySchemaAsync(connection);
        await ExecuteAsync(connection, "UPDATE Ratings SET Rating=99 WHERE Id=1");
        Assert.ThrowsAny<Exception>(() => DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(99.0, await ScalarAsync(connection, "SELECT Rating FROM Ratings WHERE Id=1"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('VersionInfo','Ratings_migration','Episodes_migration')"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('CacheMetadata') WHERE name='RatingsCount'"));
        Assert.Equal(25L, await ScalarAsync(connection, "SELECT EpisodesResolved FROM LibraryStats"));
        await ExecuteAsync(connection, "UPDATE Ratings SET Rating=9.3 WHERE Id=1");
        Assert.True(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(93L, await ScalarAsync(connection, "SELECT RatingTenths FROM Ratings WHERE Id=1"));
        Assert.Equal(5L, await ScalarAsync(connection, "SELECT COUNT(*) FROM VersionInfo"));
    }

    [Fact]
    public async Task CancellationAfterFirstMigrationRollsBackWholeBatch()
    {
        using var connection = await OpenAsync();
        await CreateLegacySchemaAsync(connection);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var logger = new CancellingLogger(cancellation);
        Assert.ThrowsAny<OperationCanceledException>(() => DatabaseMigrations.Upgrade(connection, logger, cancellation.Token));
        Assert.True(logger.Cancelled);
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name='VersionInfo'"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM Ratings"));
        Assert.Equal(9.300000190734863, await ScalarAsync(connection, "SELECT Rating FROM Ratings WHERE Id=1"));
        Assert.True(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
    }

    [Fact]
    public async Task FutureMigrationVersionIsRejectedWithoutChangingTheDatabase()
    {
        using var connection = await OpenAsync();
        DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token);
        await ExecuteAsync(connection, "INSERT INTO VersionInfo(Version, AppliedOn, Description) VALUES(999, CURRENT_TIMESTAMP, 'future plugin')");
        Assert.Throws<NotSupportedException>(() => DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(6L, await ScalarAsync(connection, "SELECT COUNT(*) FROM VersionInfo"));
    }

    [Fact]
    public async Task FutureLegacySchemaMarkerIsRejectedAndEverythingRollsBack()
    {
        using var connection = await OpenAsync();
        await CreateLegacySchemaAsync(connection);
        await ExecuteAsync(connection, "ALTER TABLE CacheMetadata ADD COLUMN SchemaVersion INTEGER NOT NULL DEFAULT 99");
        Assert.Throws<NotSupportedException>(() => DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(99L, await ScalarAsync(connection, "SELECT SchemaVersion FROM CacheMetadata"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM Ratings"));
        Assert.Equal(9.300000190734863, await ScalarAsync(connection, "SELECT Rating FROM Ratings WHERE Id=1"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name='VersionInfo'"));
    }


    [Fact]
    public async Task ExistingMigrationHistoryResumesOnlyPendingVersions()
    {
        using var connection = await OpenAsync();
        await CreateLegacySchemaAsync(connection);
        await ExecuteAsync(connection, """
            CREATE TABLE VersionInfo (Version INTEGER NOT NULL, AppliedOn DATETIME, Description TEXT);
            CREATE UNIQUE INDEX UC_Version ON VersionInfo(Version);
            INSERT INTO VersionInfo VALUES(1,'2026-12-01T12:00:00Z','Initial IMDb cache schema');
            """);
        Assert.True(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal("2026-12-01T12:00:00Z", await ScalarAsync(connection, "SELECT AppliedOn FROM VersionInfo WHERE Version=1"));
        Assert.Equal(5L, await ScalarAsync(connection, "SELECT COUNT(*) FROM VersionInfo"));
        Assert.Equal(93L, await ScalarAsync(connection, "SELECT RatingTenths FROM Ratings WHERE Id=1"));
        Assert.False(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
    }

    [Fact]
    public async Task AlreadyCancelledMigrationDoesNotTouchDatabase()
    {
        using var connection = await OpenAsync();
        await CreateLegacySchemaAsync(connection);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await cancellation.CancelAsync();
        Assert.ThrowsAny<OperationCanceledException>(() => DatabaseMigrations.Upgrade(connection, NullLogger.Instance, cancellation.Token));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name='VersionInfo'"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM Ratings"));
    }


    [Fact]
    public async Task SavingStatisticsAlsoMigratesAndCompactsLegacyDatabase()
    {
        using (var connection = await OpenAsync())
        {
            await CreateLegacySchemaAsync(connection);
        }

        using var manager = new IMDbRatingsManager(NullLogger.Instance, DatabasePath);
        await manager.SaveLibraryEpisodeStatsAsync(200, 40, 35, DateTime.UtcNow, Token);
        using var observer = await OpenAsync();
        Assert.Equal(93L, await ScalarAsync(observer, "SELECT RatingTenths FROM Ratings WHERE Id=1"));
        Assert.Equal(5L, await ScalarAsync(observer, "SELECT COUNT(*) FROM VersionInfo"));
        Assert.Equal(200L, await ScalarAsync(observer, "SELECT EpisodesTotal FROM LibraryStats"));
        Assert.Equal(0L, await ScalarAsync(observer, "PRAGMA freelist_count"));
        Assert.Equal("2026-12-01T12:34:56Z", await ScalarAsync(observer, "SELECT UpdatedUtc FROM CacheMetadata"));
    }


    [Fact]
    public async Task LegacyMigrationPreservesEpisodeZeroAndItsRating()
    {
        using var connection = await OpenAsync();
        await CreateLegacySchemaAsync(connection);
        await ExecuteAsync(connection, "INSERT INTO Episodes VALUES(10,1,0,1)");
        Assert.True(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT Id FROM Episodes WHERE ParentId=10 AND Season=1 AND Episode=0"));
        Assert.Equal(93L, await ScalarAsync(connection, "SELECT RatingTenths FROM Ratings WHERE Id=1"));
        Assert.Equal(3L, await ScalarAsync(connection, "SELECT EpisodesCount FROM CacheMetadata"));
        Assert.Equal("2026-12-01T12:34:56Z", await ScalarAsync(connection, "SELECT UpdatedUtc FROM CacheMetadata"));
        Assert.Equal(5L, await ScalarAsync(connection, "SELECT COUNT(*) FROM VersionInfo"));
        Assert.Equal("ok", await ScalarAsync(connection, "PRAGMA integrity_check"));
    }

    [Fact]
    public async Task VersionSevenCacheAllowsZeroAfterOnlyTheNewMigration()
    {
        using var connection = await OpenAsync();
        await CreateLegacySchemaAsync(connection);
        DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token);
        await ExecuteAsync(connection, """
            CREATE TABLE Episodes_old (
                ParentId INTEGER NOT NULL CHECK (ParentId > 0),
                Season INTEGER NOT NULL CHECK (Season >= 0),
                Episode INTEGER NOT NULL CHECK (Episode > 0),
                Id INTEGER NOT NULL CHECK (Id > 0),
                PRIMARY KEY (ParentId, Season, Episode)) WITHOUT ROWID;
            INSERT INTO Episodes_old SELECT ParentId,Season,Episode,Id FROM Episodes;
            DROP TABLE Episodes;
            ALTER TABLE Episodes_old RENAME TO Episodes;
            DELETE FROM VersionInfo WHERE Version>=4;
            """);
        var previousHistory = await ScalarAsync(connection, "SELECT group_concat(AppliedOn, ',') FROM VersionInfo WHERE Version<4");
        Assert.True(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(previousHistory, await ScalarAsync(connection, "SELECT group_concat(AppliedOn, ',') FROM VersionInfo WHERE Version<4"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM Episodes"));
        await ExecuteAsync(connection, "INSERT INTO Episodes VALUES(10,1,0,1)");
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT Id FROM Episodes WHERE ParentId=10 AND Season=1 AND Episode=0"));
        Assert.Equal("2026-12-01T12:34:56Z", await ScalarAsync(connection, "SELECT UpdatedUtc FROM CacheMetadata"));
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(connection, "INSERT INTO Episodes VALUES(10,1,-1,1)"));
        Assert.False(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
    }


    [Fact]
    public async Task PreviouslyMigratedCacheWithoutMetadataGetsCountsAndUnknownTimestamp()
    {
        using var connection = await OpenAsync();
        await CreateLegacySchemaAsync(connection);
        DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token);
        await ExecuteAsync(connection, "DELETE FROM VersionInfo WHERE Version=5; DELETE FROM CacheMetadata");
        Assert.True(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT RatingsCount FROM CacheMetadata"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT EpisodesCount FROM CacheMetadata"));
        Assert.Equal(DBNull.Value, await ScalarAsync(connection, "SELECT UpdatedUtc FROM CacheMetadata"));
        Assert.Equal(string.Empty, await ScalarAsync(connection, "SELECT Settings FROM CacheMetadata"));
        Assert.Equal(5L, await ScalarAsync(connection, "SELECT COUNT(*) FROM VersionInfo"));
        Assert.Equal(25L, await ScalarAsync(connection, "SELECT EpisodesResolved FROM LibraryStats"));
        Assert.False(DatabaseMigrations.Upgrade(connection, NullLogger.Instance, Token));
    }

    private sealed class CancellingLogger(CancellationTokenSource cancellation) : ILogger
    {
        public bool Cancelled { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.Contains("InitialSchema", StringComparison.Ordinal) && message.Contains("migrated", StringComparison.Ordinal))
            {
                Cancelled = true;
                cancellation.Cancel();
            }
        }
    }
}
