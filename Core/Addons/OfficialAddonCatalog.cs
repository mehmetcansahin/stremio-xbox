using System;
using System.Collections.Generic;

namespace Stremio.Addons;

public static class OfficialAddonCatalog
{
    public static Uri CinemetaTransportUrl { get; } =
        new("https://v3-cinemeta.strem.io/manifest.json");

    public static Uri WatchHubTransportUrl { get; } =
        new("https://watchhub.strem.io/manifest.json");

    public static Uri PublicDomainMoviesTransportUrl { get; } =
        new("https://caching.stremio.net/publicdomainmovies.now.sh/manifest.json");

    public static Uri OpenSubtitlesTransportUrl { get; } =
        new("https://opensubtitles-v3.strem.io/manifest.json");

    public static IReadOnlyList<Uri> DefaultTransportUrls { get; } =
    [
        CinemetaTransportUrl,
        WatchHubTransportUrl,
        PublicDomainMoviesTransportUrl,
        OpenSubtitlesTransportUrl,
    ];

    public static IReadOnlyList<AddonDescriptor> CreateFallbackDescriptors()
    {
        string[] movieGenres =
        [
            "Action", "Adventure", "Animation", "Biography", "Comedy", "Crime",
            "Documentary", "Drama", "Family", "Fantasy", "History", "Horror",
            "Mystery", "Romance", "Sci-Fi", "Sport", "Thriller", "War", "Western",
        ];
        string[] seriesGenres =
        [
            .. movieGenres,
            "Reality-TV", "Talk-Show", "Game-Show",
        ];
        var topMovie = new AddonCatalogDescriptor(
            "movie",
            "top",
            "Popular",
            ["search", "genre", "skip"],
            [],
            movieGenres);
        var topSeries = new AddonCatalogDescriptor(
            "series",
            "top",
            "Popular",
            ["search", "genre", "skip"],
            [],
            seriesGenres);

        return
        [
            new AddonDescriptor(
                new AddonManifest(
                    "com.linvo.cinemeta",
                    "3",
                    "Cinemeta",
                    "The official addon for movie and series catalogs",
                    null,
                    ["movie", "series"],
                    ["tt"],
                    [
                        new AddonResourceDescriptor("catalog", [], []),
                        new AddonResourceDescriptor("meta", [], []),
                    ],
                    [topMovie, topSeries]),
                CinemetaTransportUrl,
                IsOfficial: true,
                IsProtected: true),
            new AddonDescriptor(
                new AddonManifest(
                    "org.stremio.watchhub",
                    "1",
                    "WatchHub",
                    "Find where to stream movies and series from subscription providers.",
                    null,
                    ["movie", "series"],
                    ["tt"],
                    [new AddonResourceDescriptor("stream", [], [])],
                    []),
                WatchHubTransportUrl,
                IsOfficial: true),
            new AddonDescriptor(
                new AddonManifest(
                    "org.stremio.pubdomainmovies",
                    "1",
                    "Public Domain Movies",
                    "Torrents for public domain movies.",
                    new Uri("https://johnserv531.github.io/gh-images/1586344884.jpg"),
                    ["movie"],
                    ["tt"],
                    [
                        new AddonResourceDescriptor("catalog", [], []),
                        new AddonResourceDescriptor("stream", [], []),
                    ],
                    [
                        new AddonCatalogDescriptor(
                            "movie",
                            "publicdomainmovies",
                            "Public Domain Movies",
                            ["search", "skip"],
                            [],
                            []),
                    ]),
                PublicDomainMoviesTransportUrl,
                IsOfficial: true),
            new AddonDescriptor(
                new AddonManifest(
                    "org.stremio.opensubtitlesv3",
                    "1",
                    "OpenSubtitles v3",
                    "Official subtitles addon.",
                    null,
                    ["movie", "series"],
                    ["tt"],
                    [new AddonResourceDescriptor("subtitles", [], [])],
                    []),
                OpenSubtitlesTransportUrl,
                IsOfficial: true),
        ];
    }
}
