namespace Jellyfin.Plugin.ImdbRatingsNg;

/// <summary>
/// Identifies a title directly or an episode by its parent and position.
/// </summary>
internal readonly record struct RatingLookup(
    string? ImdbId,
    string? SeriesImdbId = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null);

/// <summary>
/// Contains the identified title and its optional IMDb rating.
/// </summary>
internal readonly record struct RatingResult(string? ImdbId, float? Rating);
