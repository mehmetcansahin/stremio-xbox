using System;
using System.Collections.Generic;
using System.Text;

namespace Stremio.Addons;

public static class AddonRequestBuilder
{
    public static bool TryConvertAddonDeepLink(Uri deepLink, out Uri? manifestUri)
    {
        ArgumentNullException.ThrowIfNull(deepLink);
        manifestUri = null;
        if (!string.Equals(
                deepLink.Scheme,
                "stremio",
                StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(deepLink.Host))
        {
            return false;
        }

        try
        {
            manifestUri = NormalizeManifestUri(deepLink.OriginalString);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// True for a plain-http address that <see cref="NormalizeManifestUri"/>
    /// rejects only because it is not HTTPS (loopback http stays allowed), so
    /// the install UI can say which scheme to use instead of "Invalid link".
    /// </summary>
    public static bool IsInsecureRemoteManifestUrl(string? value)
    {
        return Uri.TryCreate(value?.Trim(), UriKind.Absolute, out Uri? uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.IsLoopback;
    }

    public static Uri NormalizeManifestUri(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Addon manifest URL cannot be empty.", nameof(value));

        string normalized = value.Trim();
        if (normalized.StartsWith("stremio://", StringComparison.OrdinalIgnoreCase))
            normalized = "https://" + normalized["stremio://".Length..];

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri))
            throw new FormatException("Addon manifest URL is invalid.");

        bool isLoopback = uri.IsLoopback;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !(isLoopback && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            throw new FormatException("Addon manifests must use HTTPS, except for loopback development URLs.");
        }

        if (uri.AbsolutePath.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath.EndsWith("/stremio/v1", StringComparison.OrdinalIgnoreCase))
        {
            return uri;
        }

        var builder = new UriBuilder(uri)
        {
            Fragment = string.Empty,
            Path = uri.AbsolutePath.TrimEnd('/') + "/manifest.json",
        };
        return builder.Uri;
    }

    public static Uri BuildResourceUri(
        Uri transportUrl,
        string resource,
        string type,
        string id,
        IReadOnlyDictionary<string, string>? extras = null)
    {
        ArgumentNullException.ThrowIfNull(transportUrl);
        ValidateSegment(resource, nameof(resource));
        ValidateSegment(type, nameof(type));
        ValidateSegment(id, nameof(id));

        UriBuilder builder;
        if (string.Equals(resource, "catalog", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                transportUrl.DnsSafeHost,
                "v3-cinemeta.strem.io",
                StringComparison.OrdinalIgnoreCase) &&
            !ContainsExtra(extras, "search"))
        {
            // Cinemeta redirects every catalog call to this canonical origin.
            // Building ordinary catalog pages directly avoids an extra Xbox TLS
            // session. Search is intentionally excluded: the canonical `top`
            // service ignores its search extra and returns the unfiltered popular
            // catalog, while the v3 transport serves the real search response.
            builder = new UriBuilder("https://cinemeta-catalogs.strem.io/top/");
        }
        else
        {
            builder = new UriBuilder(transportUrl)
            {
                Fragment = string.Empty,
            };
        }

        string rootPath = builder.Path;
        if (rootPath.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))
            rootPath = rootPath[..^"manifest.json".Length];
        else
            rootPath = rootPath.TrimEnd('/') + "/";

        var path = new StringBuilder(rootPath)
            .Append(Uri.EscapeDataString(resource))
            .Append('/')
            .Append(Uri.EscapeDataString(type))
            .Append('/')
            .Append(Uri.EscapeDataString(id));

        if (extras is { Count: > 0 })
        {
            path.Append('/');
            bool first = true;
            foreach (KeyValuePair<string, string> extra in extras)
            {
                if (string.IsNullOrWhiteSpace(extra.Key) || extra.Value is null)
                    continue;

                if (!first)
                    path.Append('&');
                path.Append(Uri.EscapeDataString(extra.Key));
                path.Append('=');
                path.Append(Uri.EscapeDataString(extra.Value));
                first = false;
            }
        }

        path.Append(".json");
        builder.Path = path.ToString();
        return builder.Uri;
    }

    private static bool ContainsExtra(
        IReadOnlyDictionary<string, string>? extras,
        string name)
    {
        if (extras is null)
            return false;

        foreach (string key in extras.Keys)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static Uri BuildConfigurationUri(Uri transportUrl)
    {
        ArgumentNullException.ThrowIfNull(transportUrl);
        var builder = new UriBuilder(transportUrl)
        {
            Fragment = string.Empty,
        };
        string path = builder.Path;
        builder.Path = path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase)
            ? path[..^"manifest.json".Length] + "configure"
            : path.TrimEnd('/') + "/configure";
        return builder.Uri;
    }

    private static void ValidateSegment(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Protocol route segments cannot be empty.", parameterName);
    }
}
