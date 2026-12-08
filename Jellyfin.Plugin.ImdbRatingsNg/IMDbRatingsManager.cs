using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ImdbRatingsNg.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.ImdbRatingsNg
{
    /// <summary>
    /// Manages the downloading, caching, and retrieval of IMDb ratings using an embedded SQLite database.
    /// </summary>
    public class IMDbRatingsManager : IDisposable
    {
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _databaseLocks = new();
        private static readonly ConcurrentDictionary<string, byte> _updatingPaths = new();
        private static readonly HttpClient _defaultHttpClient = new HttpClient();
        private static readonly ConcurrentDictionary<string, (DateTime RetryAfter, string Settings)> _retryTimes = new();
        private readonly ILogger _logger;
        private readonly string _dbPath;
        private readonly HttpClient _httpClient;
        private readonly Func<PluginConfiguration> _getConfiguration;
        private bool _disposed;
        private bool _schemaReady;

        /// <summary>
        /// Initializes a new instance of the <see cref="IMDbRatingsManager"/> class.
        /// </summary>
        /// <param name="logger">Logger.</param>
        public IMDbRatingsManager(ILogger logger)
        {
            _logger = logger;
            _httpClient = _defaultHttpClient;
            _getConfiguration = () => Plugin.Instance?.Configuration ?? new PluginConfiguration();

            // Store the database inside the Jellyfin Plugin Data folder
            var dataPath = Plugin.Instance?.DataFolderPath ?? Path.GetTempPath();
            Directory.CreateDirectory(dataPath);
            _dbPath = Path.Combine(dataPath, "imdbratings.db");
            MigrateOldDatabase(dataPath);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="IMDbRatingsManager"/> class with a custom database path (used for testing).
        /// </summary>
        /// <param name="logger">Logger.</param>
        /// <param name="dbPath">Database path.</param>
        /// <param name="httpClient">Optional HTTP client for dataset requests.</param>
        /// <param name="getConfiguration">Optional configuration accessor.</param>
        internal IMDbRatingsManager(
            ILogger logger,
            string dbPath,
            HttpClient? httpClient = null,
            Func<PluginConfiguration>? getConfiguration = null)
        {
            _logger = logger;
            _dbPath = Path.GetFullPath(dbPath);
            _httpClient = httpClient ?? _defaultHttpClient;
            _getConfiguration = getConfiguration ?? (() => Plugin.Instance?.Configuration ?? new PluginConfiguration());
        }

        /// <summary>
        /// Gets a value indicating whether a database update is currently in progress.
        /// </summary>
        public static bool IsUpdating => !_updatingPaths.IsEmpty;

        private SemaphoreSlim UpdateLock => _locks.GetOrAdd(_dbPath, _ => new SemaphoreSlim(1, 1));

        private SemaphoreSlim DatabaseLock => _databaseLocks.GetOrAdd(_dbPath, _ => new SemaphoreSlim(1, 1));

        /// <summary>
        /// Delete the database file.
        /// </summary>
        public void DeleteDatabse()
        {
            File.Delete(_dbPath);
            _schemaReady = false;
        }

        /// <summary>
        /// Load or update the database.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Task.</returns>
        public async Task PrepareDatabase(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_updatingPaths.ContainsKey(_dbPath) && await HasRatingsAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await UpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (File.Exists(_dbPath))
                {
                    await MigrateSchemaAsync(cancellationToken).ConfigureAwait(false);
                }

                var configured = _getConfiguration();
                var config = new PluginConfiguration
                {
                    DatabaseRefreshIntervalHours = configured.DatabaseRefreshIntervalHours,
                    EnableEpisodeResolution = configured.EnableEpisodeResolution,
                    DatasetUrl = string.IsNullOrWhiteSpace(configured.DatasetUrl) ? "https://datasets.imdbws.com/title.ratings.tsv.gz" : configured.DatasetUrl,
                    EpisodeDatasetUrl = string.IsNullOrWhiteSpace(configured.EpisodeDatasetUrl) ? "https://datasets.imdbws.com/title.episode.tsv.gz" : configured.EpisodeDatasetUrl
                };
                var settings = GetCacheSettings(config);
                var metadata = await ReadCacheMetadataAsync(cancellationToken).ConfigureAwait(false);
                int interval = config.DatabaseRefreshIntervalHours > 0 ? config.DatabaseRefreshIntervalHours : 24;
                if (metadata.HasValue && metadata.Value.UpdatedUtc.HasValue && metadata.Value.Settings == settings
                    && DateTime.UtcNow - metadata.Value.UpdatedUtc.Value < TimeSpan.FromHours(interval))
                {
                    return;
                }

                bool usableCache = await HasRatingsAsync(cancellationToken).ConfigureAwait(false);
                if (usableCache && _retryTimes.TryGetValue(_dbPath, out var retry)
                    && retry.Settings == settings && DateTime.UtcNow < retry.RetryAfter)
                {
                    return;
                }

                _updatingPaths.TryAdd(_dbPath, 0);
                try
                {
                    await RefreshDatabase(config, cancellationToken).ConfigureAwait(false);
                    _retryTimes.TryRemove(_dbPath, out _);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (usableCache && (ex is HttpRequestException or IOException or InvalidDataException or SqliteException or OperationCanceledException))
                {
                    _retryTimes[_dbPath] = (DateTime.UtcNow.AddMinutes(5), settings);
                    _logger.LogWarning(ex, "IMDb download failed; using the previous ratings database. Retrying in five minutes.");
                }
            }
            finally
            {
                _updatingPaths.TryRemove(_dbPath, out _);
                UpdateLock.Release();
            }
        }

        private static string GetCacheSettings(PluginConfiguration config)
        {
            return string.Join("\n", config.DatasetUrl, config.EnableEpisodeResolution ? config.EpisodeDatasetUrl : string.Empty, config.EnableEpisodeResolution);
        }

        internal static async Task WriteCacheMetadataAsync(
            SqliteConnection connection,
            PluginConfiguration config,
            DateTime updatedUtc,
            CancellationToken cancellationToken = default)
        {
            DatabaseMigrations.Upgrade(connection, NullLogger.Instance, cancellationToken);
            int ratingsCount = await CountTableAsync(connection, "Ratings", cancellationToken).ConfigureAwait(false);
            int episodesCount = await CountTableAsync(connection, "Episodes", cancellationToken).ConfigureAwait(false);
            await WriteCacheMetadataAsync(connection, config, updatedUtc, ratingsCount, episodesCount, null, cancellationToken).ConfigureAwait(false);
        }

        private static async Task WriteCacheMetadataAsync(
            SqliteConnection connection,
            PluginConfiguration config,
            DateTime updatedUtc,
            int ratingsCount,
            int episodesCount,
            SqliteTransaction? transaction,
            CancellationToken cancellationToken)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR REPLACE INTO CacheMetadata (Id, UpdatedUtc, Settings, RatingsCount, EpisodesCount)
                VALUES (1, @updated, @settings, @ratings, @episodes);
                """;
            command.Parameters.AddWithValue("@updated", updatedUtc.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("@settings", GetCacheSettings(config));
            command.Parameters.AddWithValue("@ratings", ratingsCount);
            command.Parameters.AddWithValue("@episodes", episodesCount);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        private static async Task<int> CountTableAsync(SqliteConnection connection, string table, CancellationToken cancellationToken)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=@table)";
            command.Parameters.AddWithValue("@table", table);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 0)
            {
                return 0;
            }

            command.Parameters.Clear();
            switch (table)
            {
                case "Ratings":
                    command.CommandText = "SELECT COUNT(*) FROM Ratings";
                    break;
                case "Episodes":
                    command.CommandText = "SELECT COUNT(*) FROM Episodes";
                    break;
                case "Episodes_new":
                    command.CommandText = "SELECT COUNT(*) FROM Episodes_new";
                    break;
                default:
                    throw new ArgumentException("Unexpected IMDb table name.", nameof(table));
            }

            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }

        private async Task<(DateTime? UpdatedUtc, string Settings, int RatingsCount, int EpisodesCount)?> ReadCacheMetadataAsync(CancellationToken cancellationToken)
        {
            if (!File.Exists(_dbPath))
            {
                return null;
            }

            try
            {
                using var connection = OpenConnection(_dbPath, readOnly: true);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT UpdatedUtc, Settings, RatingsCount, EpisodesCount FROM CacheMetadata WHERE Id = 1";
                using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    DateTime? updated = null;
                    if (!await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false)
                        && DateTime.TryParse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                    {
                        updated = parsed;
                    }

                    return (updated, reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3));
                }
            }
            catch (SqliteException)
            {
                // Caches without dataset metadata must be refreshed, regardless of their file timestamps.
            }

            return null;
        }

        private async Task<bool> HasRatingsAsync(CancellationToken cancellationToken)
        {
            if (!File.Exists(_dbPath))
            {
                return false;
            }

            try
            {
                using var connection = OpenConnection(_dbPath, readOnly: true);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT EXISTS(SELECT 1 FROM Ratings)";
                return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
            }
            catch (SqliteException)
            {
                return false;
            }
        }

        private static SqliteConnection OpenConnection(string path, bool readOnly = false)
        {
            return new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString());
        }

        /// <summary>
        /// Gets the current status of the IMDb ratings database.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A <see cref="DatabaseStatus"/> instance.</returns>
        public async Task<DatabaseStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_updatingPaths.ContainsKey(_dbPath))
            {
                return new DatabaseStatus
                {
                    DatabaseExists = File.Exists(_dbPath),
                    IsUpdating = true,
                    EnableEpisodeResolution = _getConfiguration().EnableEpisodeResolution
                };
            }

            await UpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (File.Exists(_dbPath))
                {
                    await MigrateSchemaAsync(cancellationToken).ConfigureAwait(false);
                }

                await DatabaseLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    DatabaseLock.Release();
                }
            }
            finally
            {
                UpdateLock.Release();
            }
        }

        private async Task MigrateSchemaAsync(CancellationToken cancellationToken)
        {
            if (_schemaReady)
            {
                return;
            }

            await DatabaseLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var connection = OpenConnection(_dbPath);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                if (DatabaseMigrations.Upgrade(connection, _logger, cancellationToken))
                {
                    await CompactDatabaseAsync(connection, cancellationToken).ConfigureAwait(false);
                }

                _schemaReady = true;
            }
            finally
            {
                DatabaseLock.Release();
            }
        }

        private async Task<DatabaseStatus> ReadStatusAsync(CancellationToken cancellationToken)
        {
            bool exists = File.Exists(_dbPath);
            var metadata = await ReadCacheMetadataAsync(cancellationToken).ConfigureAwait(false);
            var status = new DatabaseStatus
            {
                DatabaseExists = exists,
                LastModifiedUtc = metadata?.UpdatedUtc,
                SizeBytes = exists ? new FileInfo(_dbPath).Length : 0,
                TotalRatings = metadata?.RatingsCount,
                TotalEpisodes = metadata?.EpisodesCount,
                EnableEpisodeResolution = _getConfiguration().EnableEpisodeResolution,
                RefreshIntervalHours = _getConfiguration().DatabaseRefreshIntervalHours,
                DatasetUrl = _getConfiguration().DatasetUrl,
                EpisodeDatasetUrl = _getConfiguration().EpisodeDatasetUrl
            };
            if (exists)
            {
                try
                {
                    using var connection = OpenConnection(_dbPath, readOnly: true);
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='LibraryStats')";
                    if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0)
                    {
                        command.CommandText = "SELECT LastScanUtc, EpisodesTotal, EpisodesMissingId, EpisodesResolved FROM LibraryStats WHERE Id = 1";
                        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            if (!await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false) && DateTime.TryParse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var scanned))
                            {
                                status.LastLibraryScanUtc = scanned;
                            }

                            status.LibraryEpisodesTotal = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt32(1);
                            status.LibraryEpisodesMissingId = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt32(2);
                            status.LibraryEpisodesResolved = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt32(3);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (SqliteException ex)
                {
                    _logger.LogWarning(ex, "Could not read IMDb library scan statistics.");
                }
            }

            return status;
        }

        /// <summary>
        /// Gets the IMDb rating for a specific title ID, updating the cache if needed.
        /// </summary>
        /// <param name="imdbId">The IMDb ID (e.g., tt0111161).</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The average rating, or null if not found.</returns>
        public async Task<float?> GetRatingAsync(string imdbId, CancellationToken cancellationToken = default)
        {
            return (await LookupRatingAsync(new RatingLookup(imdbId), cancellationToken).ConfigureAwait(false)).Rating;
        }

        /// <summary>
        /// Resolves an episode IMDb ID using its parent series and position.
        /// </summary>
        /// <param name="seriesImdbId">The parent series IMDb ID.</param>
        /// <param name="seasonNumber">The season number.</param>
        /// <param name="episodeNumber">The episode number.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The episode IMDb ID, or null.</returns>
        public async Task<string?> GetEpisodeImdbIdAsync(
            string seriesImdbId,
            int seasonNumber,
            int episodeNumber,
            CancellationToken cancellationToken = default)
        {
            return (await LookupRatingAsync(new RatingLookup(null, seriesImdbId, seasonNumber, episodeNumber), cancellationToken).ConfigureAwait(false)).ImdbId;
        }

        internal async Task<RatingResult> LookupRatingAsync(RatingLookup lookup, CancellationToken cancellationToken = default)
        {
            return (await GetRatingsAsync(new[] { lookup }, cancellationToken).ConfigureAwait(false))[0];
        }

        [SuppressMessage("Security", "CA2100", Justification = "SQL is generated from fixed fragments and integer offsets; all lookup values are parameters.")]
        internal async Task<IReadOnlyList<RatingResult>> GetRatingsAsync(
            IReadOnlyList<RatingLookup> lookups,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var results = new RatingResult[lookups.Count];
            var parsed = new List<(int Position, int? Id, int? Parent, int? Season, int? Episode)>();
            bool resolveEpisodes = _getConfiguration().EnableEpisodeResolution;
            for (int i = 0; i < lookups.Count; i++)
            {
                var lookup = lookups[i];
                if (TryParseImdbId(lookup.ImdbId, out int id))
                {
                    parsed.Add((i, id, null, null, null));
                }
                else if (string.IsNullOrWhiteSpace(lookup.ImdbId) && resolveEpisodes
                    && TryParseImdbId(lookup.SeriesImdbId, out int parent)
                    && lookup.SeasonNumber is >= 0 && lookup.EpisodeNumber is >= 0)
                {
                    parsed.Add((i, null, parent, lookup.SeasonNumber, lookup.EpisodeNumber));
                }
            }

            if (parsed.Count == 0)
            {
                return results;
            }

            await PrepareDatabase(cancellationToken).ConfigureAwait(false);
            await DatabaseLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var connection = OpenConnection(_dbPath, readOnly: true);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                const int BatchSize = 128;
                using var snapshot = BeginReadSnapshot(connection);
                for (int start = 0; start < parsed.Count; start += BatchSize)
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = snapshot;
                    var sql = new StringBuilder("WITH Requests(Position, Id, Parent, Season, Episode) AS (VALUES ");
                    int count = Math.Min(BatchSize, parsed.Count - start);
                    for (int offset = 0; offset < count; offset++)
                    {
                        if (offset > 0)
                        {
                            sql.Append(',');
                        }

                        var item = parsed[start + offset];
                        sql.Append(CultureInfo.InvariantCulture, $"({item.Position},@id{offset},@parent{offset},@season{offset},@episode{offset})");
                        command.Parameters.AddWithValue($"@id{offset}", (object?)item.Id ?? DBNull.Value);
                        command.Parameters.AddWithValue($"@parent{offset}", (object?)item.Parent ?? DBNull.Value);
                        command.Parameters.AddWithValue($"@season{offset}", (object?)item.Season ?? DBNull.Value);
                        command.Parameters.AddWithValue($"@episode{offset}", (object?)item.Episode ?? DBNull.Value);
                    }

                    sql.Append("""
                        ) SELECT q.Position, COALESCE(q.Id,e.Id), r.RatingTenths / 10.0
                        FROM Requests q
                        LEFT JOIN Episodes e ON q.Id IS NULL
                            AND e.ParentId=q.Parent AND e.Season=q.Season AND e.Episode=q.Episode
                        LEFT JOIN Ratings r ON r.Id=COALESCE(q.Id,e.Id)
                        """);

                    command.CommandText = sql.ToString();
                    using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        int position = reader.GetInt32(0);
                        results[position] = new RatingResult(
                            await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : $"tt{reader.GetInt32(1):D7}",
                            await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : (float)reader.GetDouble(2));
                    }
                }

                return results;
            }
            finally
            {
                DatabaseLock.Release();
            }
        }

        // A deferred transaction can read a WAL snapshot through a read-only connection.
        private static SqliteTransaction BeginReadSnapshot(SqliteConnection connection) => connection.BeginTransaction(deferred: true);

        private static bool TryParseImdbId(string? imdbId, out int numericId)
        {
            numericId = 0;
            return !string.IsNullOrWhiteSpace(imdbId)
                && imdbId.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(imdbId.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out numericId)
                && numericId > 0;
        }

        /// <summary>
        /// Persists episode resolution scan statistics for display on the plugin configuration page.
        /// </summary>
        /// <param name="total">Total episodes evaluated.</param>
        /// <param name="missingId">Episodes that were missing an IMDb ID.</param>
        /// <param name="resolved">Missing episodes successfully resolved.</param>
        /// <param name="scanTimeUtc">The UTC timestamp of the scan.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        public async Task SaveLibraryEpisodeStatsAsync(
            int total,
            int missingId,
            int resolved,
            DateTime scanTimeUtc,
            CancellationToken cancellationToken = default)
        {
            var dataPath = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dataPath))
            {
                Directory.CreateDirectory(dataPath);
            }

            await UpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await SaveLibraryEpisodeStatsCoreAsync(total, missingId, resolved, scanTimeUtc, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                UpdateLock.Release();
            }
        }

        private async Task SaveLibraryEpisodeStatsCoreAsync(
            int total,
            int missingId,
            int resolved,
            DateTime scanTimeUtc,
            CancellationToken cancellationToken)
        {
            await DatabaseLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var connection = OpenConnection(_dbPath);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

                if (!_schemaReady)
                {
                    if (DatabaseMigrations.Upgrade(connection, _logger, cancellationToken))
                    {
                        await CompactDatabaseAsync(connection, cancellationToken).ConfigureAwait(false);
                    }

                    _schemaReady = true;
                }

                using var command = connection.CreateCommand();
                command.CommandText = @"
                    INSERT OR REPLACE INTO LibraryStats (Id, LastScanUtc, EpisodesTotal, EpisodesMissingId, EpisodesResolved)
                    VALUES (1, @lastScan, @total, @missing, @resolved);";

                command.Parameters.AddWithValue("@lastScan", scanTimeUtc.ToString("o", CultureInfo.InvariantCulture));
                command.Parameters.AddWithValue("@total", total);
                command.Parameters.AddWithValue("@missing", missingId);
                command.Parameters.AddWithValue("@resolved", resolved);

                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not save library episode stats to database");
            }
            finally
            {
                DatabaseLock.Release();
            }
        }

        internal static Task<int> ImportRatingsAsync(SqliteConnection connection, TextReader reader, CancellationToken cancellationToken = default)
        {
            return ImportRatingsAsync(connection, reader, "Ratings", cancellationToken);
        }

        [SuppressMessage("Security", "CA2100", Justification = "CreateTableSql validates the table against a fixed allowlist; all imported values are parameters.")]
        private static async Task<int> ImportRatingsAsync(
            SqliteConnection connection,
            TextReader reader,
            string table,
            CancellationToken cancellationToken)
        {
            using var createCmd = connection.CreateCommand();

            createCmd.CommandText = CreateTableSql(table, ratings: true);
            await createCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // Prepare reusable insert command
            using var insertCmd = connection.CreateCommand();
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = $"INSERT INTO {table} (Id, RatingTenths) VALUES (@id, @rating)";
            var idParam = insertCmd.Parameters.Add("@id", SqliteType.Integer);
            var ratingParam = insertCmd.Parameters.Add("@rating", SqliteType.Integer);

            var header = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (header != "tconst\taverageRating\tnumVotes")
            {
                throw new InvalidDataException("Unexpected IMDb dataset header.");
            }

            int entryCount = 0;
            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) != null)
            {
                // 1. Treat the line as a mathematical window in memory
                ReadOnlySpan<char> span = line.AsSpan();

                // 2. Find the first tab character
                int firstTab = span.IndexOf('\t');
                if (firstTab < 0)
                {
                    continue;
                }

                // 3. Slice the window to get the ID and the rest of the line
                ReadOnlySpan<char> idSpan = span.Slice(0, firstTab);
                ReadOnlySpan<char> remainder = span.Slice(firstTab + 1);

                // 4. Find the second tab character
                int secondTab = remainder.IndexOf('\t');
                ReadOnlySpan<char> ratingSpan = secondTab >= 0 ? remainder.Slice(0, secondTab) : remainder;

                // 5. Parse the spans directly into numbers
                if (idSpan.StartsWith("tt", StringComparison.Ordinal) && int.TryParse(idSpan.Slice(2), NumberStyles.None, CultureInfo.InvariantCulture, out int numericId) && numericId > 0)
                {
                    if (decimal.TryParse(ratingSpan, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal rating) && rating >= 1 && rating <= 10 && decimal.Truncate(rating * 10) == rating * 10)
                    {
                        // Insert into database
                        idParam.Value = numericId;
                        ratingParam.Value = (int)(rating * 10);
                        await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                        entryCount++;
                    }
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return entryCount;
        }

        internal static Task<int> ImportEpisodesAsync(SqliteConnection connection, TextReader reader, CancellationToken cancellationToken = default)
        {
            return ImportEpisodesAsync(connection, reader, "Episodes", cancellationToken);
        }

        [SuppressMessage("Security", "CA2100", Justification = "CreateTableSql validates the table against a fixed allowlist; all imported values are parameters.")]
        private static async Task<int> ImportEpisodesAsync(
            SqliteConnection connection,
            TextReader reader,
            string table,
            CancellationToken cancellationToken)
        {
            using var createCmd = connection.CreateCommand();

            createCmd.CommandText = CreateTableSql(table, ratings: false);
            await createCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            using var insertCmd = connection.CreateCommand();
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = $"INSERT OR REPLACE INTO {table} (ParentId, Season, Episode, Id) VALUES (@parentId, @season, @episode, @id)";
            var parentParam = insertCmd.Parameters.Add("@parentId", SqliteType.Integer);
            var seasonParam = insertCmd.Parameters.Add("@season", SqliteType.Integer);
            var epParam = insertCmd.Parameters.Add("@episode", SqliteType.Integer);
            var idParam = insertCmd.Parameters.Add("@id", SqliteType.Integer);

            var header = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (header != "tconst\tparentTconst\tseasonNumber\tepisodeNumber")
            {
                throw new InvalidDataException("Unexpected IMDb episode dataset header.");
            }

            int entryCount = 0;
            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) != null)
            {
                // Format: tconst \t parentTconst \t seasonNumber \t episodeNumber
                ReadOnlySpan<char> span = line.AsSpan();

                int firstTab = span.IndexOf('\t');
                if (firstTab < 0)
                {
                    continue;
                }

                ReadOnlySpan<char> idSpan = span.Slice(0, firstTab);
                ReadOnlySpan<char> rem1 = span.Slice(firstTab + 1);

                int secondTab = rem1.IndexOf('\t');
                if (secondTab < 0)
                {
                    continue;
                }

                ReadOnlySpan<char> parentSpan = rem1.Slice(0, secondTab);
                ReadOnlySpan<char> rem2 = rem1.Slice(secondTab + 1);

                int thirdTab = rem2.IndexOf('\t');
                ReadOnlySpan<char> seasonSpan = thirdTab >= 0 ? rem2.Slice(0, thirdTab) : rem2;
                ReadOnlySpan<char> episodeSpan = thirdTab >= 0 ? rem2.Slice(thirdTab + 1) : ReadOnlySpan<char>.Empty;

                int fourthTab = episodeSpan.IndexOf('\t');
                if (fourthTab >= 0)
                {
                    episodeSpan = episodeSpan.Slice(0, fourthTab);
                }

                if (idSpan.StartsWith("tt", StringComparison.Ordinal) && int.TryParse(idSpan.Slice(2), NumberStyles.None, CultureInfo.InvariantCulture, out int episodeId)
                    && parentSpan.StartsWith("tt", StringComparison.Ordinal) && int.TryParse(parentSpan.Slice(2), NumberStyles.None, CultureInfo.InvariantCulture, out int parentId)
                    && int.TryParse(seasonSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seasonNum)
                    && int.TryParse(episodeSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int episodeNum)
                    && episodeId > 0 && parentId > 0 && seasonNum >= 0 && episodeNum >= 0)
                {
                    parentParam.Value = parentId;
                    seasonParam.Value = seasonNum;
                    epParam.Value = episodeNum;
                    idParam.Value = episodeId;
                    await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    entryCount++;
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return entryCount;
        }

        private void MigrateOldDatabase(string dataPath)
        {
            TryMigrateDatabase(_dbPath, dataPath, _logger);
        }

        internal static bool TryMigrateDatabase(string currentDbPath, string dataPath, ILogger? logger = null)
        {
            if (File.Exists(currentDbPath))
            {
                return false;
            }

            var parentDir = Path.GetDirectoryName(dataPath);
            if (string.IsNullOrEmpty(parentDir))
            {
                return false;
            }

            var oldDbPath = Path.Combine(parentDir, "IMDb Ratings", "imdbratings.db");
            if (File.Exists(oldDbPath))
            {
                try
                {
                    logger?.LogInformation("Found existing IMDb ratings database at {0}. Migrating to {1}...", oldDbPath, currentDbPath);

                    var currentDir = Path.GetDirectoryName(currentDbPath);
                    if (!string.IsNullOrEmpty(currentDir))
                    {
                        Directory.CreateDirectory(currentDir);
                    }

                    File.Copy(oldDbPath, currentDbPath, overwrite: false);

                    if (File.Exists(oldDbPath + "-wal"))
                    {
                        File.Copy(oldDbPath + "-wal", currentDbPath + "-wal", overwrite: true);
                    }

                    if (File.Exists(oldDbPath + "-shm"))
                    {
                        File.Copy(oldDbPath + "-shm", currentDbPath + "-shm", overwrite: true);
                    }

                    logger?.LogInformation("Successfully migrated IMDb ratings database.");
                    return true;
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Failed to migrate old IMDb ratings database from {0}", oldDbPath);
                }
            }

            return false;
        }

        private static string CreateTableSql(string table, bool ratings)
        {
            if (table != (ratings ? "Ratings" : "Episodes") && table != (ratings ? "Ratings_new" : "Episodes_new"))
            {
                throw new ArgumentException("Unexpected IMDb table name.", nameof(table));
            }

            return ratings
                ? $"CREATE TABLE IF NOT EXISTS {table} (Id INTEGER PRIMARY KEY CHECK (Id > 0), RatingTenths INTEGER NOT NULL CHECK (typeof(RatingTenths) = 'integer' AND RatingTenths BETWEEN 10 AND 100))"
                : $"CREATE TABLE IF NOT EXISTS {table} (ParentId INTEGER NOT NULL CHECK (ParentId > 0), Season INTEGER NOT NULL CHECK (Season >= 0), Episode INTEGER NOT NULL CHECK (Episode >= 0), Id INTEGER NOT NULL CHECK (Id > 0), PRIMARY KEY (ParentId, Season, Episode)) WITHOUT ROWID";
        }

        [SuppressMessage("Security", "CA2100", Justification = "CreateTableSql receives the constant Episodes_new and validates its table name.")]
        private async Task RefreshDatabase(PluginConfiguration config, CancellationToken cancellationToken)
        {
            var directory = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var ratingsStream = await _httpClient.GetStreamAsync(config.DatasetUrl, cancellationToken).ConfigureAwait(false);
            bool initializeSchema = !File.Exists(_dbPath);
            using var connection = OpenConnection(_dbPath);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -64000;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (initializeSchema)
            {
                DatabaseMigrations.Upgrade(connection, _logger, cancellationToken);
                _schemaReady = true;
            }

            bool committed = false;
            try
            {
                await DropStagingTablesAsync(connection, cancellationToken).ConfigureAwait(false);
                int ratingsCount;
                using (var gzip = new GZipStream(ratingsStream, CompressionMode.Decompress))
                using (var reader = new StreamReader(gzip))
                {
                    ratingsCount = await ImportRatingsAsync(connection, reader, "Ratings_new", cancellationToken).ConfigureAwait(false);
                    if (ratingsCount == 0)
                    {
                        throw new InvalidDataException("IMDb ratings dataset contains no valid ratings.");
                    }
                }

                if (config.EnableEpisodeResolution)
                {
                    using var stream = await _httpClient.GetStreamAsync(config.EpisodeDatasetUrl, cancellationToken).ConfigureAwait(false);
                    using var gzip = new GZipStream(stream, CompressionMode.Decompress);
                    using var reader = new StreamReader(gzip);
                    if (await ImportEpisodesAsync(connection, reader, "Episodes_new", cancellationToken).ConfigureAwait(false) == 0)
                    {
                        throw new InvalidDataException("IMDb episode dataset contains no valid episodes.");
                    }
                }
                else
                {
                    using var create = connection.CreateCommand();
                    create.CommandText = CreateTableSql("Episodes_new", ratings: false);
                    await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                // Replacements in the episode dataset can contain the same position more than once.
                int episodesCount = await CountTableAsync(connection, "Episodes_new", cancellationToken).ConfigureAwait(false);
                await DatabaseLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
                    {
                        using var swap = connection.CreateCommand();
                        swap.Transaction = transaction;
                        swap.CommandText = """
                            DROP TABLE IF EXISTS Ratings;
                            DROP TABLE IF EXISTS Episodes;
                            ALTER TABLE Ratings_new RENAME TO Ratings;
                            ALTER TABLE Episodes_new RENAME TO Episodes;
                            """;
                        await swap.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                        await WriteCacheMetadataAsync(connection, config, DateTime.UtcNow, ratingsCount, episodesCount, transaction, cancellationToken).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                        committed = true;
                    }

                    await CompactDatabaseAsync(connection, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    DatabaseLock.Release();
                }

                _logger.LogInformation("Finished updating IMDb database. Ratings: {Ratings}, episodes: {Episodes}.", ratingsCount, episodesCount);
            }
            finally
            {
                if (!committed)
                {
                    try
                    {
                        await DropStagingTablesAsync(connection, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (SqliteException ex)
                    {
                        _logger.LogWarning(ex, "Could not remove staging IMDb tables; the next update will clean them up.");
                    }
                }
            }
        }

        private async Task CompactDatabaseAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            try
            {
                using var compact = connection.CreateCommand();
                compact.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); VACUUM; PRAGMA wal_checkpoint(TRUNCATE);";
                await compact.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException ex)
            {
                _logger.LogWarning(ex, "IMDb tables were updated, but database compaction could not finish.");
            }
        }

        private static async Task DropStagingTablesAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE IF EXISTS Ratings_new; DROP TABLE IF EXISTS Episodes_new;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Disposes of the resources used by the manager.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the unmanaged resources used by the IMDbRatingsManager and optionally releases the managed resources.
        /// </summary>
        /// <param name="disposing">true to release both managed and unmanaged resources; false to release only unmanaged resources.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
            }
        }
    }
}
