using System.Collections.Generic;
using Jellyfin.Plugin.ImdbRatingsNg;
using Jellyfin.Plugin.ImdbRatingsNg.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.ImbdRatingsNg.Test
{
    public sealed class SeasonRatingCalculatorTests
    {
        [Fact]
        public void CalculateAverageRating_WithNullList_ReturnsNull()
        {
            List<float?>? episodes = null;
            var result = SeasonRatingCalculator.CalculateAverageRating(episodes);
            Assert.Null(result);

            List<float?>? ratings = null;
            var ratingResult = SeasonRatingCalculator.CalculateAverageRating(ratings);
            Assert.Null(ratingResult);
        }

        [Fact]
        public void CalculateAverageRating_WithEmptyList_ReturnsNull()
        {
            var episodes = new List<float?>();
            var result = SeasonRatingCalculator.CalculateAverageRating(episodes);
            Assert.Null(result);

            var ratings = new List<float?>();
            var ratingResult = SeasonRatingCalculator.CalculateAverageRating(ratings);
            Assert.Null(ratingResult);
        }

        [Fact]
        public void CalculateAverageRating_WithNoRatedEpisodes_ReturnsNull()
        {
            var episodes = new List<float?>
            {
                null,
                null
            };
            var result = SeasonRatingCalculator.CalculateAverageRating(episodes);
            Assert.Null(result);

            var ratings = new List<float?> { null, null };
            var ratingResult = SeasonRatingCalculator.CalculateAverageRating(ratings);
            Assert.Null(ratingResult);
        }

        [Fact]
        public void CalculateAverageRating_WithSingleRatedEpisode_ReturnsSameRating()
        {
            var episodes = new List<float?>
            {
                8.4f
            };
            var result = SeasonRatingCalculator.CalculateAverageRating(episodes);
            Assert.Equal(8.4f, result);
        }

        [Fact]
        public void CalculateAverageRating_WithMultipleRatedEpisodes_ReturnsCorrectAverage()
        {
            var episodes = new List<float?>
            {
                8.0f,
                9.0f
            };
            var result = SeasonRatingCalculator.CalculateAverageRating(episodes);
            Assert.Equal(8.5f, result);
        }

        [Fact]
        public void CalculateAverageRating_WithPartiallyRatedEpisodes_IgnoresUnratedEpisodes()
        {
            var episodes = new List<float?>
            {
                7.0f,
                null,
                9.0f
            };
            var result = SeasonRatingCalculator.CalculateAverageRating(episodes);
            Assert.Equal(8.0f, result);
        }

        [Fact]
        public void CalculateAverageRating_RoundsToSingleDecimalPlace()
        {
            // (8.1 + 8.2 + 8.2) / 3 = 24.5 / 3 = 8.166666... -> rounds to 8.2
            var episodes = new List<float?>
            {
                8.1f,
                8.2f,
                8.2f
            };
            var result = SeasonRatingCalculator.CalculateAverageRating(episodes);
            Assert.Equal(8.2f, result);
        }

        [Theory]
        [InlineData(0, 8.0f)]
        [InlineData(25, 8.0f)]
        [InlineData(50, 8.0f)]
        [InlineData(51, null)]
        [InlineData(75, null)]
        [InlineData(100, null)]
        public void CalculateAverageRating_WithMinPercentage_RespectsThreshold(int minPercentage, float? expectedRating)
        {
            // 4 episodes total, 2 rated (50% rated)
            var episodes = new List<float?>
            {
                7.0f,
                9.0f,
                null,
                null
            };

            var result = SeasonRatingCalculator.CalculateAverageRating(episodes, episodes.Count, minPercentage);
            Assert.Equal(expectedRating, result);
        }

        [Fact]
        public void ApplyRating_WithCommunityTarget_UpdatesOnlyCommunityRating()
        {
            var movie = new Movie { CommunityRating = null, CriticRating = null };
            bool updated = RatingHelper.ApplyRating(movie, 8.5f, RatingTarget.Community);

            Assert.True(updated);
            Assert.Equal(8.5f, movie.CommunityRating);
            Assert.Null(movie.CriticRating);

            // Re-applying same rating returns false
            Assert.False(RatingHelper.ApplyRating(movie, 8.5f, RatingTarget.Community));
        }

        [Fact]
        public void ApplyRating_WithCriticTarget_UpdatesOnlyCriticRating()
        {
            var movie = new Movie { CommunityRating = null, CriticRating = null };
            bool updated = RatingHelper.ApplyRating(movie, 7.8f, RatingTarget.Critic);

            Assert.True(updated);
            Assert.Null(movie.CommunityRating);
            Assert.Equal(7.8f, movie.CriticRating);

            // Re-applying same rating returns false
            Assert.False(RatingHelper.ApplyRating(movie, 7.8f, RatingTarget.Critic));
        }

        [Fact]
        public void ApplyRating_WithBothTarget_UpdatesBothRatings()
        {
            var movie = new Movie { CommunityRating = null, CriticRating = null };
            bool updated = RatingHelper.ApplyRating(movie, 9.1f, RatingTarget.Both);

            Assert.True(updated);
            Assert.Equal(9.1f, movie.CommunityRating);
            Assert.Equal(9.1f, movie.CriticRating);

            // Re-applying same rating returns false
            Assert.False(RatingHelper.ApplyRating(movie, 9.1f, RatingTarget.Both));
        }

        [Fact]
        public void ApplyRating_WithNullItemOrRating_ReturnsFalse()
        {
            Assert.False(RatingHelper.ApplyRating(null, 8.0f, RatingTarget.Community));

            var movie = new Movie { CommunityRating = 8.0f };
            Assert.False(RatingHelper.ApplyRating(movie, null, RatingTarget.Community));
        }

        [Theory]
        [InlineData(float.NaN)]
        [InlineData(float.PositiveInfinity)]
        [InlineData(0.0f)]
        [InlineData(10.1f)]
        public void ApplyRating_RejectsInvalidRatings(float rating)
        {
            var movie = new Movie { CommunityRating = 7.0f };
            Assert.False(RatingHelper.ApplyRating(movie, rating, RatingTarget.Both));
            Assert.Equal(7.0f, movie.CommunityRating);
            Assert.Null(movie.CriticRating);
        }

        [Fact]
        public void ApplyRating_RespectsLockedItems()
        {
            var movie = new Movie { CommunityRating = 7.0f, CriticRating = 8.0f, IsLocked = true };
            Assert.False(RatingHelper.ApplyRating(movie, 9.0f, RatingTarget.Both));
            Assert.Equal(7.0f, movie.CommunityRating);
            Assert.Equal(8.0f, movie.CriticRating);
        }

        [Fact]
        public void PluginConfiguration_DefaultValues_AreCorrect()
        {
            var config = new PluginConfiguration();
            Assert.Equal(24, config.DatabaseRefreshIntervalHours);
            Assert.Equal(0, config.MinEpisodePercentageForSeasonRating);
            Assert.Equal("https://datasets.imdbws.com/title.ratings.tsv.gz", config.DatasetUrl);
            Assert.Equal(RatingTarget.Community, config.RatingTarget);

            config.DatabaseRefreshIntervalHours = 48;
            config.MinEpisodePercentageForSeasonRating = 50;
            config.DatasetUrl = "https://custom.mirror/title.ratings.tsv.gz";
            config.RatingTarget = RatingTarget.Both;

            Assert.Equal(48, config.DatabaseRefreshIntervalHours);
            Assert.Equal(50, config.MinEpisodePercentageForSeasonRating);
            Assert.Equal("https://custom.mirror/title.ratings.tsv.gz", config.DatasetUrl);
            Assert.Equal(RatingTarget.Both, config.RatingTarget);
        }
    }
}
