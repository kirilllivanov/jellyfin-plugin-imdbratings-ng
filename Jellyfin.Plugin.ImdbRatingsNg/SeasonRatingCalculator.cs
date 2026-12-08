using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.ImdbRatingsNg
{
    /// <summary>
    /// Helper class to calculate aggregated IMDb ratings for seasons.
    /// </summary>
    public static class SeasonRatingCalculator
    {
        /// <summary>
        /// Calculates a season average using only ratings found in the IMDb dataset.
        /// </summary>
        /// <param name="episodes">The library episodes in the season.</param>
        /// <param name="cache">The IMDb database.</param>
        /// <param name="libraryManager">The library manager used to identify parent series.</param>
        /// <param name="minPercentage">Minimum percentage of episodes with an IMDb rating.</param>
        /// <param name="resolveMissingIds">Whether missing episode IDs may be resolved.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The season average, or null when insufficient IMDb ratings exist.</returns>
        public static async Task<float?> CalculateImdbAverageRatingAsync(
            IEnumerable<Episode> episodes,
            IMDbRatingsManager cache,
            ILibraryManager libraryManager,
            int minPercentage = 0,
            bool resolveMissingIds = true,
            CancellationToken cancellationToken = default)
        {
            var lookups = new List<RatingLookup>();
            var seriesIds = new Dictionary<Guid, string?>();
            foreach (var episode in episodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var imdbId = episode.GetProviderId(MetadataProvider.Imdb);
                string? seriesImdbId = null;
                if (string.IsNullOrWhiteSpace(imdbId) && resolveMissingIds && episode.SeriesId != Guid.Empty)
                {
                    if (!seriesIds.TryGetValue(episode.SeriesId, out seriesImdbId))
                    {
                        seriesImdbId = (libraryManager.GetItemById(episode.SeriesId) as Series)?.GetProviderId(MetadataProvider.Imdb);
                        seriesIds[episode.SeriesId] = seriesImdbId;
                    }
                }

                lookups.Add(new RatingLookup(imdbId, seriesImdbId, episode.ParentIndexNumber, episode.IndexNumber));
            }

            var results = await cache.GetRatingsAsync(lookups, cancellationToken).ConfigureAwait(false);
            return CalculateAverageRating(results.Select(result => result.Rating), results.Count, minPercentage);
        }

        /// <summary>
        /// Calculates the average rating from a collection of nullable rating values.
        /// </summary>
        /// <param name="ratings">The collection of ratings.</param>
        /// <param name="totalEpisodeCount">Total number of episodes in the season.</param>
        /// <param name="minPercentage">The minimum percentage (0-100) of rated episodes required.</param>
        /// <returns>The rounded average rating, or null if no valid ratings are present or threshold is not met.</returns>
        public static float? CalculateAverageRating(IEnumerable<float?>? ratings, int totalEpisodeCount = 0, int minPercentage = 0)
        {
            if (ratings == null)
            {
                return null;
            }

            var validRatings = ratings
                .Where(r => r.HasValue && float.IsFinite(r.Value) && r.Value >= 1 && r.Value <= 10)
                .Select(r => r!.Value)
                .ToList();

            if (validRatings.Count == 0)
            {
                return null;
            }

            int total = totalEpisodeCount > 0 ? totalEpisodeCount : validRatings.Count;
            minPercentage = Math.Clamp(minPercentage, 0, 100);
            if (minPercentage > 0)
            {
                double percentage = (double)validRatings.Count / total * 100.0;
                if (percentage < minPercentage)
                {
                    return null;
                }
            }

            double average = validRatings.Average();
            return (float)Math.Round(average, 1, MidpointRounding.AwayFromZero);
        }
    }
}
