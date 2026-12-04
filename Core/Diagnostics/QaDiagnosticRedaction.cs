using System;
using System.Text.RegularExpressions;
using Stremio.Torrents;

namespace Stremio.Diagnostics;

/// <summary>
/// Removes secrets from QA diagnostic text. Addon URLs carry their
/// configuration, often a debrid API key, in path segments (for example
/// <c>/realdebrid=KEY/</c>), so a URL keeps only its scheme, host, port,
/// segment count and file extension. Query strings, fragments and userinfo
/// never survive. A salted fingerprint lets one run correlate repeated URLs.
/// </summary>
public static partial class QaDiagnosticRedaction
{
    public const int MaximumTextLength = 4096;

    public static string RedactUrl(string? value, string salt)
    {
        ArgumentNullException.ThrowIfNull(salt);
        if (string.IsNullOrWhiteSpace(value))
            return "";

        string input = value.Trim();
        string fingerprint = "#fp-" + TorrentExperimentRedaction.Fingerprint(input, salt)[..12];
        if (input.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            Match hash = MagnetInfoHash().Match(input);
            return hash.Success
                ? "magnet:?xt=urn:btih:" + hash.Groups["hash"].Value.ToLowerInvariant()
                : "magnet:" + fingerprint;
        }

        if (!Uri.TryCreate(input, UriKind.Absolute, out Uri? uri))
            return "[url]" + fingerprint;

        string authority = uri.IsDefaultPort || uri.Port < 0
            ? uri.Host
            : uri.Host + ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return uri.Scheme + "://" + authority + "/" + DescribePath(uri.AbsolutePath) + fingerprint;
    }

    /// <summary>
    /// A request target for transport and image logs: the host and the path's
    /// depth and extension (<c>torrentio.strem.fun &lt;path:5.json&gt;</c>).
    /// The space keeps <see cref="RedactText"/> from reading it as a URL again.
    /// </summary>
    public static string DescribeEndpoint(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.Host + " " + DescribePath(uri.AbsolutePath);
    }

    /// <summary>
    /// Redacts free text such as exception messages and trace lines: URLs
    /// with or without a scheme, e-mail addresses, and key=value secrets.
    /// </summary>
    public static string RedactText(string? value, string salt)
    {
        ArgumentNullException.ThrowIfNull(salt);
        if (string.IsNullOrEmpty(value))
            return "";

        string text = SchemeUrl().Replace(value, match =>
            KeepTrailingPunctuation(match.Value, url => RedactUrl(url, salt)));
        text = HostPath().Replace(text, match =>
            KeepTrailingPunctuation(match.Value, hostPath => RedactHostPath(hostPath, salt)));
        text = EmailAddress().Replace(text, "[email]");
        text = BearerToken().Replace(text, "${scheme} [redacted]");
        text = SecretAssignment().Replace(text, "${name}${separator}[redacted]");
        return text.Length > MaximumTextLength
            ? text[..MaximumTextLength] + "..."
            : text;
    }

    // URLs match greedily up to whitespace or quotes (addon configuration
    // paths contain ',' and '|'), so give sentence punctuation back.
    private static string KeepTrailingPunctuation(string match, Func<string, string> redact)
    {
        int end = match.Length;
        while (end > 0 && ".,;:!)]}".Contains(match[end - 1], StringComparison.Ordinal))
            end--;
        return redact(match[..end]) + match[end..];
    }

    private static string RedactHostPath(string hostPath, string salt)
    {
        int slash = hostPath.IndexOf('/', StringComparison.Ordinal);
        return hostPath[..slash] + "/" + DescribePath(hostPath[slash..]) +
            "#fp-" + TorrentExperimentRedaction.Fingerprint(hostPath, salt)[..12];
    }

    // "<path:3.mp4>" keeps the container and depth, never segment text.
    private static string DescribePath(string path)
    {
        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string extension = "";
        if (segments.Length > 0)
        {
            string last = segments[^1];
            int dot = last.LastIndexOf('.');
            if (dot > 0 && FileExtension().IsMatch(last[(dot + 1)..]))
                extension = last[dot..].ToLowerInvariant();
        }

        return "<path:" + segments.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            extension + ">";
    }

    [GeneratedRegex(@"\b[A-Za-z][A-Za-z0-9+.\-]{1,15}:(?://|\?)[^\s""'<>]*")]
    private static partial Regex SchemeUrl();

    [GeneratedRegex(@"(?<![A-Za-z0-9@/.\-])(?<host>(?:[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,24}(?::[0-9]{1,5})?)(?<path>/[^\s""'<>]*)")]
    private static partial Regex HostPath();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailAddress();

    [GeneratedRegex(@"(?i)\b(?<scheme>bearer|basic)\s+[A-Za-z0-9._~+/=\-]{8,}")]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"(?i)\b(?<name>auth[_\-]?key|api[_\-]?key|access[_\-]?token|refresh[_\-]?token|token|password|passwd|secret|authorization|cookie|session[_\-]?id)(?<separator>""?\s*[:=]\s*""?)[^\s"",;&}]+")]
    private static partial Regex SecretAssignment();

    [GeneratedRegex(@"(?i)xt=urn:btih:(?<hash>[0-9a-f]{40}|[a-z2-7]{32})(?![0-9a-z])")]
    private static partial Regex MagnetInfoHash();

    [GeneratedRegex(@"^[A-Za-z0-9]{1,5}$")]
    private static partial Regex FileExtension();
}
