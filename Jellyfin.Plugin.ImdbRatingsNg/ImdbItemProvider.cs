#nullable disable

#pragma warning disable CS1591, SA1300

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ImdbRatingsNg;
using Jellyfin.Plugin.ImdbRatingsNg.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace MediaBrowser.Providers.Plugins.Imdb
{
    public class ImdbItemProvider :
        IRemoteMetadataProvider<Series, SeriesInfo>, ICustomMetadataProvider<Series>,
        IRemoteMetadataProvider<Movie, MovieInfo>, ICustomMetadataProvider<Movie>,
        IRemoteMetadataProvider<Episode, EpisodeInfo>, ICustomMetadataProvider<Episode>,
        IRemoteMetadataProvider<Season, SeasonInfo>, ICustomMetadataProvider<Season>,
        IHasOrder, IDisposable
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;
        private readonly ILogger _logger;
        private IMDbRatingsManager _cache;
        private bool _disposed;

        public ImdbItemProvider(
            IHttpClientFactory httpClientFactory,
            ILibraryManager libraryManager,
            IFileSystem fileSystem,
            IServerConfigurationManager configurationManager,
            IProviderManager providerManager,
            ILogger<ImdbItemProvider> logger)
            : this(httpClientFactory, libraryManager, fileSystem, configurationManager, providerManager, logger, new IMDbRatingsManager(logger))
        {
        }

        internal ImdbItemProvider(
            IHttpClientFactory httpClientFactory,
            ILibraryManager libraryManager,
            IFileSystem fileSystem,
            IServerConfigurationManager configurationManager,
            IProviderManager providerManager,
            ILogger<ImdbItemProvider> logger,
            IMDbRatingsManager cache)
        {
            _httpClientFactory = httpClientFactory;
            _libraryManager = libraryManager;
            _providerManager = providerManager;
            _logger = logger;
            _cache = cache;
        }

        public string Name => "The Internet Movie Database Ratings";

        // Run after all primary metadata fetchers (TMDb, TheTVDB, OMDb, etc.) so IMDb IDs are already populated
        public int Order => 100;

        private async Task<MetadataResult<TBase>> GetResult<TBase, TLookupInfo>(TLookupInfo info, CancellationToken cancellationToken)
                        where TBase : BaseItem, IHasLookupInfo<TLookupInfo>, new()
                        where TLookupInfo : ItemLookupInfo, new()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = new MetadataResult<TBase>
            {
                QueriedById = true,
                Item = new TBase(),
                HasMetadata = false
            };

            var imdbId = info.GetProviderId(MetadataProvider.Imdb);
            if (string.IsNullOrWhiteSpace(imdbId))
            {
                return result;
            }

            float? rating = await _cache.GetRatingAsync(imdbId, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Fetched IMDb rating for ID '{0}': {1}", imdbId, rating);

            if (rating.HasValue)
            {
                var target = Plugin.Instance?.Configuration.RatingTarget ?? RatingTarget.Community;
                RatingHelper.ApplyRating(result.Item, rating, target);
                result.HasMetadata = true;
            }

            return result;
        }

        public Task<MetadataResult<Series>> GetMetadata(SeriesInfo info, CancellationToken cancellationToken)
        {
            return GetResult<Series, SeriesInfo>(info, cancellationToken);
        }

        public Task<MetadataResult<Movie>> GetMetadata(MovieInfo info, CancellationToken cancellationToken)
        {
            return GetResult<Movie, MovieInfo>(info, cancellationToken);
        }

        public async Task<MetadataResult<Episode>> GetMetadata(EpisodeInfo info, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = new MetadataResult<Episode>
            {
                QueriedById = true,
                Item = new Episode(),
                HasMetadata = false
            };

            var imdbId = info.GetProviderId(MetadataProvider.Imdb);
            string seriesImdbId = null;
            if (string.IsNullOrWhiteSpace(imdbId) && (Plugin.Instance?.Configuration.EnableEpisodeResolution ?? true))
            {
                info.SeriesProviderIds?.TryGetValue(MetadataProvider.Imdb.ToString(), out seriesImdbId);
            }

            var lookup = await _cache.LookupRatingAsync(
                new RatingLookup(imdbId, seriesImdbId, info.ParentIndexNumber, info.IndexNumber), cancellationToken).ConfigureAwait(false);
            float? rating = lookup.Rating;
            _logger.LogInformation("Fetched IMDb rating for ID '{0}': {1}", lookup.ImdbId, rating);

            if (rating.HasValue)
            {
                var target = Plugin.Instance?.Configuration.RatingTarget ?? RatingTarget.Community;
                RatingHelper.ApplyRating(result.Item, rating, target);
                result.HasMetadata = true;
            }

            return result;
        }

        public Task<MetadataResult<Season>> GetMetadata(SeasonInfo info, CancellationToken cancellationToken)
        {
            return Task.FromResult(new MetadataResult<Season>
            {
                QueriedById = true,
                Item = new Season(),
                HasMetadata = false
            });
        }

        public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        {
            return FetchItemRatingAsync(item, cancellationToken);
        }

        public Task<ItemUpdateType> FetchAsync(Series item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        {
            return FetchItemRatingAsync(item, cancellationToken);
        }

        public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        {
            return FetchItemRatingAsync(item, cancellationToken);
        }

        public async Task<ItemUpdateType> FetchAsync(Season item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(item);

            var episodes = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ParentId = item.Id,
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                IsVirtualItem = false
            }).OfType<Episode>().ToList();

            var target = Plugin.Instance?.Configuration.RatingTarget ?? RatingTarget.Community;
            int minPercentage = Plugin.Instance?.Configuration.MinEpisodePercentageForSeasonRating ?? 0;
            var avgRating = await SeasonRatingCalculator.CalculateImdbAverageRatingAsync(
                episodes,
                _cache,
                _libraryManager,
                minPercentage,
                Plugin.Instance?.Configuration.EnableEpisodeResolution ?? true,
                cancellationToken).ConfigureAwait(false);
            if (avgRating.HasValue && RatingHelper.ApplyRating(item, avgRating, target, _logger))
            {
                _logger.LogInformation("Calculated average IMDb rating {Rating} for season '{SeasonName}' from episodes", avgRating.Value, item.Name);
                return ItemUpdateType.MetadataEdit;
            }

            return ItemUpdateType.None;
        }

        private async Task<ItemUpdateType> FetchItemRatingAsync(BaseItem item, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(item);

            var imdbId = item.GetProviderId(MetadataProvider.Imdb);
            var lookup = new RatingLookup(imdbId);
            if (string.IsNullOrWhiteSpace(imdbId) && item is Episode episode && (Plugin.Instance?.Configuration.EnableEpisodeResolution ?? true))
            {
                Series series = null;
                if (episode.SeriesId != Guid.Empty && _libraryManager != null)
                {
                    series = _libraryManager.GetItemById(episode.SeriesId) as Series;
                }

                if (series == null)
                {
                    try
                    {
                        series = episode.Series;
                    }
                    catch (NullReferenceException)
                    {
                        // Episode.Series may be unavailable before the library manager is initialized.
                    }
                }

                lookup = new RatingLookup(null, series?.GetProviderId(MetadataProvider.Imdb), episode.ParentIndexNumber, episode.IndexNumber);
            }

            float? rating = (await _cache.LookupRatingAsync(lookup, cancellationToken).ConfigureAwait(false)).Rating;

            if (rating.HasValue)
            {
                var target = Plugin.Instance?.Configuration.RatingTarget ?? RatingTarget.Community;
                if (RatingHelper.ApplyRating(item, rating, target, _logger))
                {
                    return ItemUpdateType.MetadataEdit;
                }
            }

            return ItemUpdateType.None;
        }

        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(SeriesInfo searchInfo, CancellationToken cancellationToken)
        {
            return GetSearchResultsInternal(searchInfo, true, cancellationToken);
        }

        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(MovieInfo searchInfo, CancellationToken cancellationToken)
        {
            return GetSearchResultsInternal(searchInfo, true, cancellationToken);
        }

        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(EpisodeInfo searchInfo, CancellationToken cancellationToken)
        {
            return GetSearchResultsInternal(searchInfo, true, cancellationToken);
        }

        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(SeasonInfo searchInfo, CancellationToken cancellationToken)
        {
            return GetSearchResultsInternal(searchInfo, true, cancellationToken);
        }

        private async Task<IEnumerable<RemoteSearchResult>> GetSearchResultsInternal(ItemLookupInfo searchInfo, bool isSearch, CancellationToken cancellationToken)
        {
            await Task.Run(() => { }, cancellationToken).ConfigureAwait(false);

            return Enumerable.Empty<RemoteSearchResult>();
        }

        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
        {
            return _httpClientFactory.CreateClient(NamedClient.Default).GetAsync(url, cancellationToken);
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
                if (disposing)
                {
                    _cache.Dispose();
                }

                _disposed = true;
            }
        }

        internal sealed class ImdbRating
        {
            public float ratingValue { get; set; }
        }

        internal sealed class ImdbData
        {
            public ImdbRating aggregateRating { get; set; }
        }
    }
}
