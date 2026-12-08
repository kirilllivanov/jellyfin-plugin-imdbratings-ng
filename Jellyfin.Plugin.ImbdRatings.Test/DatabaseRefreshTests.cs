using System.IO.Compression;
using System.Net;
using System.Text;
using Jellyfin.Plugin.ImdbRatingsNg;
using Jellyfin.Plugin.ImdbRatingsNg.Configuration;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.ImbdRatingsNg.Test;

public sealed class DatabaseRefreshTests : IDisposable
{
    private const string Ratings = "tconst\taverageRating\tnumVotes\ntt0959621\t9.0\t100\ntt0959622\t8.0\t100\n";
    private const string Episodes = "tconst\tparentTconst\tseasonNumber\tepisodeNumber\ntt0959621\ttt0903747\t1\t1\ntt0959622\ttt0903747\t1\t2\n";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"imdb_refresh_{Guid.NewGuid():N}");
    private readonly DatasetHandler _handler = new();
    private readonly PluginConfiguration _config = new()
    {
        DatasetUrl = "https://datasets.test/ratings.gz",
        EpisodeDatasetUrl = "https://datasets.test/episodes.gz",
        EnableEpisodeResolution = false
    };
    private readonly HttpClient _client;
    private readonly IMDbRatingsManager _manager;
    private CancellationToken Token => TestContext.Current.CancellationToken;
    private string DatabasePath => Path.Combine(_directory, "ratings.db");

    public DatabaseRefreshTests()
    {
        Directory.CreateDirectory(_directory);
        _client = new HttpClient(_handler);
        _manager = CreateManager();
    }

    public void Dispose()
    {
        _manager.Dispose();
        _client.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private IMDbRatingsManager CreateManager()
        => new(NullLogger.Instance, DatabasePath, _client, () => _config);

    private async Task SeedAsync(DateTime updatedUtc, bool metadata = true)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        await connection.OpenAsync(Token);
        using var reader = new StringReader(Ratings);
        await IMDbRatingsManager.ImportRatingsAsync(connection, reader, Token);
        if (metadata)
        {
            await IMDbRatingsManager.WriteCacheMetadataAsync(connection, _config, updatedUtc, Token);
        }
    }

    [Fact]
    public async Task StatisticsDoNotExtendDatasetLifetime()
    {
        var downloaded = DateTime.UtcNow.AddDays(-2);
        await SeedAsync(downloaded);
        await _manager.SaveLibraryEpisodeStatsAsync(100, 30, 25, DateTime.UtcNow, Token);
        var before = await _manager.GetStatusAsync(Token);
        Assert.Equal(downloaded, before.LastModifiedUtc);

        await _manager.PrepareDatabase(Token);

        Assert.Equal(1, _handler.RequestCount);
        var after = await _manager.GetStatusAsync(Token);
        Assert.True(after.LastModifiedUtc > downloaded);
        Assert.Equal(100, after.LibraryEpisodesTotal);
        Assert.Equal(25, after.LibraryEpisodesResolved);
    }

    [Fact]
    public async Task LegacyDatabaseIsRefreshedDespiteRecentFileTimestamp()
    {
        await SeedAsync(DateTime.UtcNow, metadata: false);
        await _manager.PrepareDatabase(Token);
        Assert.Equal(1, _handler.RequestCount);
        Assert.NotNull((await _manager.GetStatusAsync(Token)).LastModifiedUtc);
    }

    private async Task<DateTime> ExpireCacheAsync()
    {
        var downloaded = DateTime.UtcNow.AddDays(-2);
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        await connection.OpenAsync(Token);
        await IMDbRatingsManager.WriteCacheMetadataAsync(connection, _config, downloaded, Token);
        return downloaded;
    }

    private async Task<object?> ReadScalarAsync(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync(Token);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Token);
    }

    [Fact]
    public async Task RefreshUpdatesTheSameDatabaseAndRemovesMissingEntries()
    {
        _config.EnableEpisodeResolution = true;
        await _manager.PrepareDatabase(Token);
        var scanTime = DateTime.UtcNow.AddHours(-1);
        await _manager.SaveLibraryEpisodeStatsAsync(100, 30, 25, scanTime, Token);
        var downloaded = await ExpireCacheAsync();

        // An existing connection must see the committed update, without reopening another file.
        using var observer = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly;Pooling=False");
        await observer.OpenAsync(Token);
        _handler.Responder = (request, _) => Task.FromResult(DatasetHandler.GzipResponse(
            request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal)
                ? "tconst\tparentTconst\tseasonNumber\tepisodeNumber\ntt0959621\ttt0903747\t1\t3\n"
                : "tconst\taverageRating\tnumVotes\ntt0959621\t7.0\t200\n"));

        await _manager.PrepareDatabase(Token);

        using var rating = observer.CreateCommand();
        rating.CommandText = "SELECT RatingTenths / 10.0 FROM Ratings WHERE Id = 959621";
        Assert.Equal(7.0, await rating.ExecuteScalarAsync(Token));
        Assert.Null(await _manager.GetRatingAsync("tt0959622", Token));
        Assert.Null(await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 1, Token));
        Assert.Null(await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 2, Token));
        Assert.Equal("tt0959621", await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 3, Token));
        var status = await _manager.GetStatusAsync(Token);
        Assert.Equal(1, status.TotalRatings);
        Assert.Equal(1, status.TotalEpisodes);
        Assert.True(status.LastModifiedUtc > downloaded);
        Assert.Equal(scanTime, status.LastLibraryScanUtc);
        Assert.Equal(100, status.LibraryEpisodesTotal);
        Assert.Equal(25, status.LibraryEpisodesResolved);
        Assert.Equal("ok", await ReadScalarAsync("PRAGMA quick_check"));
        Assert.False(File.Exists(DatabasePath + ".tmp"));
    }

    [Fact]
    public async Task InvalidEpisodesRollBackRatingsMappingsAndTimestamp()
    {
        _config.EnableEpisodeResolution = true;
        await _manager.PrepareDatabase(Token);
        var downloaded = await ExpireCacheAsync();
        _handler.Responder = (request, _) => Task.FromResult(DatasetHandler.GzipResponse(
            request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal)
                ? "tconst\tparentTconst\tseasonNumber\tepisodeNumber\n"
                : Ratings.Replace("9.0", "7.0", StringComparison.Ordinal)));

        await _manager.PrepareDatabase(Token);

        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
        Assert.Equal("tt0959621", await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 1, Token));
        Assert.Equal("tt0959622", await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 2, Token));
        var status = await _manager.GetStatusAsync(Token);
        Assert.Equal(downloaded, status.LastModifiedUtc);
        Assert.Equal(2, status.TotalRatings);
        Assert.Equal(2, status.TotalEpisodes);
    }

    [Fact]
    public async Task MetadataWriteFailureRollsBackBothImportedDatasets()
    {
        _config.EnableEpisodeResolution = true;
        await _manager.PrepareDatabase(Token);
        var downloaded = await ExpireCacheAsync();
        using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync(Token);
            using var trigger = connection.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER RejectCacheMetadata BEFORE INSERT ON CacheMetadata
                BEGIN SELECT RAISE(ABORT, 'simulated metadata write failure'); END;
                """;
            await trigger.ExecuteNonQueryAsync(Token);
        }

        _handler.Responder = (request, _) => Task.FromResult(DatasetHandler.GzipResponse(
            request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal)
                ? "tconst\tparentTconst\tseasonNumber\tepisodeNumber\ntt0959622\ttt0903747\t1\t3\n"
                : Ratings.Replace("9.0", "7.0", StringComparison.Ordinal)));

        await _manager.PrepareDatabase(Token);

        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
        Assert.Equal("tt0959621", await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 1, Token));
        Assert.Null(await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 3, Token));
        Assert.Equal(downloaded, (await _manager.GetStatusAsync(Token)).LastModifiedUtc);
        Assert.Equal("ok", await ReadScalarAsync("PRAGMA quick_check"));
        Assert.Equal(0L, await ReadScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('Ratings_new', 'Episodes_new')"));
    }

    [Fact]
    public async Task CancellationAfterRatingsImportRollsBackAndAllowsRetry()
    {
        _config.EnableEpisodeResolution = true;
        await _manager.PrepareDatabase(Token);
        var downloaded = await ExpireCacheAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var episodesRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Responder = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal))
            {
                episodesRequested.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return DatasetHandler.GzipResponse(Episodes);
            }

            return DatasetHandler.GzipResponse(Ratings.Replace("9.0", "7.0", StringComparison.Ordinal));
        };

        var update = _manager.PrepareDatabase(cancellation.Token);
        await episodesRequested.Task.WaitAsync(Token);
        // A statistics writer waiting for the refresh must not hold up readers.
        var saveStats = _manager.SaveLibraryEpisodeStatsAsync(12, 5, 4, DateTime.UtcNow, Token);
        Assert.False(saveStats.IsCompleted);

        // The staged ratings have changed, but lookups must still see the complete old snapshot.
        using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", readTimeout.Token));
            Assert.Equal("tt0959622", await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 2, readTimeout.Token));
        }

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update);
        await saveStats;
        Assert.Equal(12, (await _manager.GetStatusAsync(Token)).LibraryEpisodesTotal);

        Assert.Equal(9.0, await ReadScalarAsync("SELECT RatingTenths / 10.0 FROM Ratings WHERE Id = 959621"));
        Assert.Equal(2L, await ReadScalarAsync("SELECT COUNT(*) FROM Episodes"));
        Assert.Equal(downloaded, (await _manager.GetStatusAsync(Token)).LastModifiedUtc);
        _handler.Responder = null;
        await _manager.PrepareDatabase(Token);
        Assert.True((await _manager.GetStatusAsync(Token)).LastModifiedUtc > downloaded);
    }

    [Fact]
    public async Task DisablingEpisodeResolutionClearsOldMappings()
    {
        _config.EnableEpisodeResolution = true;
        await _manager.PrepareDatabase(Token);
        _config.EnableEpisodeResolution = false;

        await _manager.PrepareDatabase(Token);

        var status = await _manager.GetStatusAsync(Token);
        Assert.Equal(0, status.TotalEpisodes);
        Assert.Equal(2, status.TotalRatings);
        Assert.Equal(3, _handler.RequestCount);
    }

    [Fact]
    public async Task FreshDatabaseNeedsNoNetwork()
    {
        await SeedAsync(DateTime.UtcNow);
        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
        Assert.Equal(0, _handler.RequestCount);
    }

    [Fact]
    public async Task NetworkFailureUsesOldRatingsAndBacksOffAcrossManagerInstances()
    {
        await SeedAsync(DateTime.UtcNow.AddDays(-2));
        _handler.Responder = (_, _) => throw new HttpRequestException("Offline");

        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
        using var second = CreateManager();
        Assert.Equal(8.0f, await second.GetRatingAsync("tt0959622", Token));

        Assert.Equal(1, _handler.RequestCount);
        Assert.False(File.Exists(DatabasePath + ".tmp"));
    }

    [Fact]
    public async Task NetworkFailureWithoutCachePropagates()
    {
        _handler.Responder = (_, _) => throw new HttpRequestException("Offline");
        await Assert.ThrowsAsync<HttpRequestException>(() => _manager.PrepareDatabase(Token));
        Assert.False(File.Exists(DatabasePath));
        Assert.False(File.Exists(DatabasePath + ".tmp"));
    }

    [Theory]
    [InlineData("tconst\taverageRating\tnumVotes\n")]
    [InlineData("<html>Proxy error</html>")]
    [InlineData("tconst\taverageRating\tnumVotes\ntt0959621\tNaN\t100\n")]
    [InlineData("tconst\taverageRating\tnumVotes\ntt0959621\t99\t100\n")]
    public async Task InvalidDatasetCannotReplaceWorkingCache(string payload)
    {
        var downloaded = DateTime.UtcNow.AddDays(-2);
        await SeedAsync(downloaded);
        _handler.Responder = (_, _) => Task.FromResult(DatasetHandler.GzipResponse(payload));
        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
        Assert.Equal(downloaded, (await _manager.GetStatusAsync(Token)).LastModifiedUtc);
        Assert.False(File.Exists(DatabasePath + ".tmp"));
    }

    [Fact]
    public async Task InvalidEpisodeDatasetDoesNotPublishPartiallyUpdatedRatings()
    {
        await SeedAsync(DateTime.UtcNow.AddDays(-2));
        _config.EnableEpisodeResolution = true;
        _handler.Responder = (request, _) => Task.FromResult(DatasetHandler.GzipResponse(
            request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal)
                ? "tconst\tparentTconst\tseasonNumber\tepisodeNumber\n"
                : Ratings.Replace("9.0", "7.0", StringComparison.Ordinal)));

        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
        Assert.Equal(2, _handler.RequestCount);
    }

    [Fact]
    public async Task EnablingEpisodeResolutionRefreshesFreshCacheImmediately()
    {
        await _manager.PrepareDatabase(Token);
        Assert.Equal(1, _handler.RequestCount);
        _config.EnableEpisodeResolution = true;

        Assert.Equal("tt0959621", await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 1, Token));
        Assert.Equal(3, _handler.RequestCount);
        Assert.Equal(2, (await _manager.GetStatusAsync(Token)).TotalEpisodes);
    }

    [Fact]
    public async Task ChangingMirrorInvalidatesFreshCache()
    {
        await _manager.PrepareDatabase(Token);
        _config.DatasetUrl = "https://new-mirror.test/ratings.gz";
        await _manager.PrepareDatabase(Token);
        Assert.Equal(2, _handler.RequestCount);
    }

    [Fact]
    public async Task ConcurrentManagersOnlyDownloadOnce()
    {
        using var second = CreateManager();
        await Task.WhenAll(_manager.PrepareDatabase(Token), second.PrepareDatabase(Token));
        Assert.Equal(1, _handler.RequestCount);
    }

    [Fact]
    public async Task CancellationDuringDownloadPreservesCacheAndReleasesLock()
    {
        var downloaded = DateTime.UtcNow.AddDays(-2);
        await SeedAsync(downloaded);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Responder = async (_, ct) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return DatasetHandler.GzipResponse(Ratings);
        };
        var refresh = _manager.PrepareDatabase(cancellation.Token);
        await entered.Task.WaitAsync(Token);
        var during = await _manager.GetStatusAsync(Token);
        Assert.True(during.IsUpdating);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);

        Assert.Equal(downloaded, (await _manager.GetStatusAsync(Token)).LastModifiedUtc);
        Assert.False(File.Exists(DatabasePath + ".tmp"));
        _handler.Responder = null;
        await _manager.PrepareDatabase(Token);
        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
    }

    [Fact]
    public async Task WaitingForRefreshCanBeCancelled()
    {
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var secondCancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Responder = async (_, ct) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return DatasetHandler.GzipResponse(Ratings);
        };
        var first = _manager.PrepareDatabase(firstCancellation.Token);
        await entered.Task.WaitAsync(Token);
        try
        {
            using var second = CreateManager();
            var waiting = second.GetRatingAsync("tt0959621", secondCancellation.Token);
            await secondCancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        finally
        {
            await firstCancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
    }

    [Fact]
    public async Task InvalidInputsDoNotDownloadAnything()
    {
        Assert.Null(await _manager.GetRatingAsync("invalid", Token));
        Assert.Null(await _manager.GetRatingAsync("tt-1", Token));
        Assert.Null(await _manager.GetRatingAsync("tt 12", Token));
        Assert.Null(await _manager.GetEpisodeImdbIdAsync("invalid", 1, 1, Token));
        Assert.Null(await _manager.GetEpisodeImdbIdAsync("tt0903747", -1, 1, Token));
        Assert.Equal(0, _handler.RequestCount);
        Assert.False(File.Exists(DatabasePath));
    }

    [Fact]
    public async Task CancelledImportRollsBack()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var reader = new CancellingReader(cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => IMDbRatingsManager.ImportRatingsAsync(connection, reader, cancellation.Token));
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM Ratings";
        Assert.Equal(0L, await count.ExecuteScalarAsync(Token));
    }

    [Theory]
    [InlineData(0, 9.0f)]
    [InlineData(50, 9.0f)]
    [InlineData(51, null)]
    public async Task SeasonAverageIgnoresRatingsFromOtherProviders(int threshold, float? expected)
    {
        await _manager.PrepareDatabase(Token);
        var first = new Episode { CommunityRating = 1.0f, CriticRating = 80.0f };
        first.SetProviderId(MetadataProvider.Imdb, "tt0959621");
        var second = new Episode { CommunityRating = 10.0f, CriticRating = 100.0f };
        second.SetProviderId(MetadataProvider.Imdb, "tt9999999");
        var result = await SeasonRatingCalculator.CalculateImdbAverageRatingAsync(
            new[] { first, second }, _manager, Substitute.For<ILibraryManager>(), threshold, false, Token);

        Assert.Equal(expected, result);
        Assert.Equal(1.0f, first.CommunityRating);
        Assert.Equal(10.0f, second.CommunityRating);
    }

    [Fact]
    public async Task SeasonAverageResolvesIdsWithoutWritingEpisodeMetadata()
    {
        _config.EnableEpisodeResolution = true;
        var series = new Series { Id = Guid.NewGuid() };
        series.SetProviderId(MetadataProvider.Imdb, "tt0903747");
        var library = Substitute.For<ILibraryManager>();
        library.GetItemById(series.Id).Returns(series);
        var episode = new Episode { SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 2, CommunityRating = 2.0f };
        Assert.Equal(8.0f, await SeasonRatingCalculator.CalculateImdbAverageRatingAsync(
            new[] { episode }, _manager, library, 100, true, Token));
        Assert.Null(episode.GetProviderId(MetadataProvider.Imdb));
        Assert.Equal(2.0f, episode.CommunityRating);
    }


    [Fact]
    public async Task RefreshCompactsDatabaseAndPreservesStatistics()
    {
        const int oldRows = 30000;
        var largeRatings = new StringBuilder("tconst\taverageRating\tnumVotes\n");
        for (int id = 1; id <= oldRows; id++)
        {
            largeRatings.Append(System.Globalization.CultureInfo.InvariantCulture, $"tt{id:D7}\t8.5\t10\n");
        }

        _handler.Responder = (_, _) => Task.FromResult(DatasetHandler.GzipResponse(largeRatings.ToString()));
        await _manager.PrepareDatabase(Token);
        Assert.Equal(oldRows, (await _manager.GetStatusAsync(Token)).TotalRatings);
        long originalSize = new FileInfo(DatabasePath).Length;
        await _manager.SaveLibraryEpisodeStatsAsync(100, 30, 25, DateTime.UtcNow, Token);
        await ExpireCacheAsync();

        _handler.Responder = null;
        await _manager.PrepareDatabase(Token);

        Assert.True(new FileInfo(DatabasePath).Length < originalSize / 2);
        Assert.Equal(0L, await ReadScalarAsync("PRAGMA freelist_count"));
        Assert.Equal("ok", await ReadScalarAsync("PRAGMA integrity_check"));
        Assert.Equal(0L, await ReadScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('Ratings_new', 'Episodes_new')"));
        var status = await _manager.GetStatusAsync(Token);
        Assert.Equal(2, status.TotalRatings);
        Assert.Equal(100, status.LibraryEpisodesTotal);
        Assert.Equal(25, status.LibraryEpisodesResolved);
        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
    }

    [Fact]
    public async Task BatchLookupKeepsOrderAcrossChunksAndResolvesUnratedEpisodes()
    {
        _config.EnableEpisodeResolution = true;
        _handler.Responder = (request, _) => Task.FromResult(DatasetHandler.GzipResponse(
            request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal)
                ? Episodes + "tt1234567\ttt0903747\t0\t1\n"
                : Ratings));
        var lookups = new List<RatingLookup>();
        for (int i = 0; i < 260; i++)
        {
            lookups.Add(i % 2 == 0 ? new RatingLookup("tt0959621") : new RatingLookup(null, "tt0903747", 1, 2));
        }

        lookups.Add(new RatingLookup(null, "tt0903747", 0, 1)); // Resolved even without a rating.
        lookups.Add(new RatingLookup("tt9999999"));
        lookups.Add(new RatingLookup("invalid"));
        lookups.Add(new RatingLookup(null, "tt0903747", 99, 1));
        var results = await _manager.GetRatingsAsync(lookups, Token);

        Assert.Equal(lookups.Count, results.Count);
        for (int i = 0; i < 260; i++)
        {
            Assert.Equal(i % 2 == 0 ? new RatingResult("tt0959621", 9.0f) : new RatingResult("tt0959622", 8.0f), results[i]);
        }

        Assert.Equal(new RatingResult("tt1234567", null), results[260]);
        Assert.Equal(new RatingResult("tt9999999", null), results[261]);
        Assert.Equal(default, results[262]);
        Assert.Equal(default, results[263]);
        Assert.Equal(2, _handler.RequestCount);
    }

    [Fact]
    public async Task DisabledResolutionDoesNotResolveMissingIdsInBatch()
    {
        await _manager.PrepareDatabase(Token);
        var results = await _manager.GetRatingsAsync(
            new[] { new RatingLookup(null, "tt0903747", 1, 1), new RatingLookup("tt0959621") }, Token);
        Assert.Equal(default, results[0]);
        Assert.Equal(new RatingResult("tt0959621", 9.0f), results[1]);
        Assert.Equal(1, _handler.RequestCount);
    }

    [Fact]
    public async Task DuplicateEpisodePositionsHaveAccuratePersistedCounts()
    {
        _config.EnableEpisodeResolution = true;
        _handler.Responder = (request, _) => Task.FromResult(DatasetHandler.GzipResponse(
            request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal)
                ? Episodes + "tt1234567\ttt0903747\t1\t1\n"
                : Ratings));
        await _manager.PrepareDatabase(Token);
        var status = await _manager.GetStatusAsync(Token);
        Assert.Equal(2, status.TotalEpisodes);
        Assert.Equal(2L, await ReadScalarAsync("SELECT EpisodesCount FROM CacheMetadata WHERE Id=1"));
        Assert.Equal("tt1234567", await _manager.GetEpisodeImdbIdAsync("tt0903747", 1, 1, Token));
    }

    [Fact]
    public async Task InterruptedRefreshLeavesNoStagingTablesAndCanRestart()
    {
        _config.EnableEpisodeResolution = true;
        _handler.Responder = (request, _) => Task.FromResult(DatasetHandler.GzipResponse(
            request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal) ? "invalid header\n" : Ratings));
        await Assert.ThrowsAsync<InvalidDataException>(() => _manager.PrepareDatabase(Token));
        Assert.Equal(0L, await ReadScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('Ratings_new', 'Episodes_new')"));
        Assert.Equal(0L, await ReadScalarAsync("SELECT COUNT(*) FROM Ratings"));
        Assert.Equal(0L, await ReadScalarAsync("SELECT COUNT(*) FROM Episodes"));
        Assert.Equal(0L, await ReadScalarAsync("SELECT COUNT(*) FROM CacheMetadata"));
        Assert.Equal(5L, await ReadScalarAsync("SELECT COUNT(*) FROM VersionInfo"));
        _handler.Responder = null;
        await _manager.PrepareDatabase(Token);
        Assert.Equal(2, (await _manager.GetStatusAsync(Token)).TotalRatings);
        Assert.Equal(2, (await _manager.GetStatusAsync(Token)).TotalEpisodes);
    }

    private async Task CreateLegacyCacheAsync()
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        await connection.OpenAsync(Token);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Ratings (Id INTEGER PRIMARY KEY, Rating REAL);
            INSERT INTO Ratings VALUES (959621,9.3);
            CREATE TABLE Episodes (ParentId INTEGER,Season INTEGER,Episode INTEGER,Id INTEGER,PRIMARY KEY(ParentId,Season,Episode)) WITHOUT ROWID;
            INSERT INTO Episodes VALUES (903747,1,1,959621);
            CREATE TABLE CacheMetadata (Id INTEGER PRIMARY KEY CHECK(Id=1),UpdatedUtc TEXT NOT NULL,Settings TEXT NOT NULL);
            INSERT INTO CacheMetadata VALUES(1,@updated,@settings);
            """;
        command.Parameters.AddWithValue("@updated", DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@settings", string.Join("\n", _config.DatasetUrl, _config.EpisodeDatasetUrl, true));
        await command.ExecuteNonQueryAsync(Token);
    }

    [Fact]
    public async Task LegacyRealRatingsRemainReadableOffline()
    {
        _config.EnableEpisodeResolution = true;
        await CreateLegacyCacheAsync();
        _handler.Responder = (_, _) => throw new HttpRequestException("Offline");
        Assert.Equal(9.3f, await _manager.GetRatingAsync("tt0959621", Token));
        Assert.Equal(new RatingResult("tt0959621", 9.3f), await _manager.LookupRatingAsync(new RatingLookup(null, "tt0903747", 1, 1), Token));
        Assert.Equal(93L, await ReadScalarAsync("SELECT RatingTenths FROM Ratings WHERE Id=959621"));
        Assert.Equal(5L, await ReadScalarAsync("SELECT COUNT(*) FROM VersionInfo"));
        Assert.Equal(0, _handler.RequestCount);
    }

    [Fact]
    public async Task LegacySchemaAndMetadataMigrateTogether()
    {
        _config.EnableEpisodeResolution = true;
        await CreateLegacyCacheAsync();
        await _manager.PrepareDatabase(Token);
        Assert.Equal(93L, await ReadScalarAsync("SELECT RatingTenths FROM Ratings WHERE Id=959621"));
        Assert.Equal("integer", await ReadScalarAsync("SELECT typeof(RatingTenths) FROM Ratings LIMIT 1"));
        Assert.Equal(5L, await ReadScalarAsync("SELECT COUNT(*) FROM VersionInfo"));
        Assert.Equal(1, (await _manager.GetStatusAsync(Token)).TotalRatings);
        Assert.Equal(1, (await _manager.GetStatusAsync(Token)).TotalEpisodes);
        Assert.Equal(0, _handler.RequestCount);
    }

    [Fact]
    public async Task CompactSchemaRejectsInvalidValues()
    {
        await _manager.PrepareDatabase(Token);
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        await connection.OpenAsync(Token);
        foreach (var sql in new[]
        {
            "INSERT INTO Ratings VALUES(0,90)",
            "INSERT INTO Ratings VALUES(1,NULL)",
            "INSERT INTO Ratings VALUES(1,9)",
            "INSERT INTO Ratings VALUES(1,101)",
            "INSERT INTO Ratings VALUES(1,85.5)",
            "INSERT INTO Episodes VALUES(0,1,1,1)",
            "INSERT INTO Episodes VALUES(1,-1,1,1)",
            "INSERT INTO Episodes VALUES(1,1,-1,1)",
            "INSERT INTO Episodes VALUES(1,1,1,-1)"
        })
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            await Assert.ThrowsAsync<SqliteException>(async () => await command.ExecuteNonQueryAsync(Token));
        }
    }

    [Fact]
    public async Task ImportValidatesRangesAndStoresExactTenths()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Token);
        using var ratings = new StringReader("""
            tconst	averageRating	numVotes
            tt0000001	1.0	1
            tt0000002	10.0	1
            tt0000003	8.7	1
            tt0000004	8.75	1
            tt0000005	0.9	1
            tt0000006	10.1	1
            tt0000000	9.0	1
            """);
        Assert.Equal(3, await IMDbRatingsManager.ImportRatingsAsync(connection, ratings, Token));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(RatingTenths, ',') FROM (SELECT RatingTenths FROM Ratings ORDER BY Id)";
        Assert.Equal("10,100,87", await command.ExecuteScalarAsync(Token));
        using var episodes = new StringReader("""
            tconst	parentTconst	seasonNumber	episodeNumber
            tt0000001	tt0000002	0	1
            tt0000000	tt0000002	1	1
            tt0000001	tt0000000	1	1
            tt0000001	tt0000002	-1	1
            tt0000001	tt0000002	1	-1
            """);
        Assert.Equal(1, await IMDbRatingsManager.ImportEpisodesAsync(connection, episodes, Token));
    }

    [Fact]
    public async Task SeasonBatchResolvesSeriesOnlyOnce()
    {
        _config.EnableEpisodeResolution = true;
        var series = new Series { Id = Guid.NewGuid() };
        series.SetProviderId(MetadataProvider.Imdb, "tt0903747");
        var library = Substitute.For<ILibraryManager>();
        library.GetItemById(series.Id).Returns(series);
        var episodes = new[]
        {
            new Episode { SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1 },
            new Episode { SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 2 }
        };
        Assert.Equal(8.5f, await SeasonRatingCalculator.CalculateImdbAverageRatingAsync(
            episodes, _manager, library, 100, true, Token));
        library.Received(1).GetItemById(series.Id);
        Assert.All(episodes, episode => Assert.Null(episode.GetProviderId(MetadataProvider.Imdb)));
    }


    [Fact]
    public async Task AbandonedStagingTablesAreReplacedOnNextRefresh()
    {
        await SeedAsync(DateTime.UtcNow.AddDays(-2));
        using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync(Token);
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE Ratings_new (Garbage TEXT);
                INSERT INTO Ratings_new VALUES ('interrupted old import');
                CREATE TABLE Episodes_new (Garbage TEXT);
                """;
            await command.ExecuteNonQueryAsync(Token);
        }

        await _manager.PrepareDatabase(Token);
        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
        Assert.Equal(2, (await _manager.GetStatusAsync(Token)).TotalRatings);
        Assert.Equal(0L, await ReadScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('Ratings_new', 'Episodes_new')"));
    }


    [Fact]
    public async Task ReadersSeeOldSnapshotWhileStagingWriteTransactionIsOpen()
    {
        await SeedAsync(DateTime.UtcNow.AddDays(-2));
        using var response = DatasetHandler.GzipResponse(Ratings.Replace("9.0", "7.0", StringComparison.Ordinal));
        using var stream = new GatedStream(await response.Content.ReadAsByteArrayAsync(Token));
        _handler.Responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
        });
        var refresh = _manager.PrepareDatabase(Token);
        await stream.Entered.Task.WaitAsync(Token);
        try
        {
            using var second = CreateManager();
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            Assert.Equal(9.0f, await second.GetRatingAsync("tt0959621", readTimeout.Token));
            Assert.False(refresh.IsCompleted);
        }
        finally
        {
            stream.Continue.SetResult();
            await refresh;
        }

        Assert.Equal(7.0f, await _manager.GetRatingAsync("tt0959621", Token));
    }

    private sealed class GatedStream(byte[] data) : MemoryStream(data)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Continue.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }


    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RefreshImportsAndResolvesEpisodeZero(int seasonNumber)
    {
        _config.EnableEpisodeResolution = true;
        _handler.Responder = (request, _) => Task.FromResult(DatasetHandler.GzipResponse(
            request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal)
                ? $"tconst\tparentTconst\tseasonNumber\tepisodeNumber\ntt0959621\ttt0903747\t{seasonNumber}\t0\n"
                : Ratings));
        Assert.Equal("tt0959621", await _manager.GetEpisodeImdbIdAsync("tt0903747", seasonNumber, 0, Token));
        Assert.Equal(new RatingResult("tt0959621", 9.0f),
            await _manager.LookupRatingAsync(new RatingLookup(null, "tt0903747", seasonNumber, 0), Token));
        Assert.Null(await _manager.GetEpisodeImdbIdAsync("tt0903747", seasonNumber, -1, Token));
        Assert.Equal(1, (await _manager.GetStatusAsync(Token)).TotalEpisodes);
    }


    [Fact]
    public async Task StatusShowsLegacyCacheCountsWithoutInventingDownloadTime()
    {
        await SeedAsync(DateTime.UtcNow, metadata: false);
        var status = await _manager.GetStatusAsync(Token);
        Assert.True(status.DatabaseExists);
        Assert.Equal(2, status.TotalRatings);
        Assert.Equal(0, status.TotalEpisodes);
        Assert.Null(status.LastModifiedUtc);
        Assert.False(status.IsUpdating);
        Assert.Equal(0, _handler.RequestCount);
        Assert.Equal(2L, await ReadScalarAsync("SELECT RatingsCount FROM CacheMetadata WHERE Id=1"));
        Assert.Equal(DBNull.Value, await ReadScalarAsync("SELECT UpdatedUtc FROM CacheMetadata WHERE Id=1"));
        using var second = CreateManager();
        var repeated = await second.GetStatusAsync(Token);
        Assert.Equal(2, repeated.TotalRatings);
        Assert.Null(repeated.LastModifiedUtc);
        Assert.Equal(0, _handler.RequestCount);
    }

    [Fact]
    public async Task UnknownDownloadTimeDoesNotPreventRefreshOrReplaceOldCacheWhenOffline()
    {
        await SeedAsync(DateTime.UtcNow, metadata: false);
        _handler.Responder = (_, _) => throw new HttpRequestException("Offline");
        Assert.Equal(9.0f, await _manager.GetRatingAsync("tt0959621", Token));
        var status = await _manager.GetStatusAsync(Token);
        Assert.Equal(2, status.TotalRatings);
        Assert.Null(status.LastModifiedUtc);
        Assert.Equal(1, _handler.RequestCount);
    }

    [Fact]
    public async Task SuccessfulRefreshReplacesUnknownTimestampWithDownloadTime()
    {
        await SeedAsync(DateTime.UtcNow, metadata: false);
        Assert.Null((await _manager.GetStatusAsync(Token)).LastModifiedUtc);
        await _manager.PrepareDatabase(Token);
        var status = await _manager.GetStatusAsync(Token);
        Assert.Equal(2, status.TotalRatings);
        Assert.NotNull(status.LastModifiedUtc);
        Assert.Equal(1, _handler.RequestCount);
    }

    [Fact]
    public async Task EmptyCacheIsNotReportedAsDownloaded()
    {
        await _manager.SaveLibraryEpisodeStatsAsync(6, 0, 0, DateTime.UtcNow, Token);
        var status = await _manager.GetStatusAsync(Token);
        Assert.True(status.DatabaseExists);
        Assert.Null(status.TotalRatings);
        Assert.Null(status.LastModifiedUtc);
        Assert.Equal(0L, await ReadScalarAsync("SELECT COUNT(*) FROM CacheMetadata"));
        Assert.Equal(0, _handler.RequestCount);
    }

    private sealed class CancellingReader(CancellationTokenSource cancellation) : StringReader(Ratings)
    {
        private int _lines;

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            if (++_lines == 2)
            {
                cancellation.Cancel();
            }

            return base.ReadLineAsync(cancellationToken);
        }
    }

    private sealed class DatasetHandler : HttpMessageHandler
    {
        private int _requestCount;
        public int RequestCount => _requestCount;
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Responder { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            return Responder?.Invoke(request, cancellationToken) ?? Task.FromResult(GzipResponse(
                request.RequestUri!.AbsolutePath.Contains("episodes", StringComparison.Ordinal) ? Episodes : Ratings));
        }

        public static HttpResponseMessage GzipResponse(string payload)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
            {
                gzip.Write(Encoding.UTF8.GetBytes(payload));
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(output.ToArray()) };
        }
    }
}
