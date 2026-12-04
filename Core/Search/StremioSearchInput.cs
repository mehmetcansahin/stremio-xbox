using System;
using Stremio.Addons;
using Stremio.Playback;

namespace Stremio.Search;

/// <summary>What the search box holds when it is submitted.</summary>
internal enum StremioSearchInputKind
{
    /// <summary>Only white space: nothing happens.</summary>
    Empty,

    /// <summary>
    /// A stremio:// link, or a QA-scheme link where the channel allows it:
    /// opened like a deep link.
    /// </summary>
    ProtocolLink,

    /// <summary>Direct HTTP(S) media or a valid magnet: played.</summary>
    PlayUrl,

    /// <summary>
    /// A magnet: input the play URL parser rejects. The web shell searches it
    /// as text; the Xbox shell says "Invalid link" and keeps it out of the
    /// search history.
    /// </summary>
    MalformedMagnet,

    /// <summary>
    /// Anything else: searched in the addons and kept in the search history.
    /// </summary>
    Text,
}

/// <summary>
/// Reads the search box: the query it holds, and whether that query is a
/// link to open or play, a broken magnet, or text to search. The packaged QA
/// media fixture is not known here; the shell checks it first, in the QA
/// channel only.
/// </summary>
internal static class StremioSearchInput
{
    /// <summary>
    /// The query the search box holds: its text without the white space
    /// around it.
    /// </summary>
    public static string Normalize(string? text) => text?.Trim() ?? string.Empty;

    public static StremioSearchInputKind Classify(string? text, bool allowQaProtocol)
    {
        string query = Normalize(text);
        if (query.Length == 0)
            return StremioSearchInputKind.Empty;
        if (Uri.TryCreate(query, UriKind.Absolute, out Uri? uri) &&
            StremioProtocolScheme.IsSupported(uri.Scheme, allowQaProtocol))
        {
            return StremioSearchInputKind.ProtocolLink;
        }
        if (StremioPlayUrlParser.TryParse(query, out _))
            return StremioSearchInputKind.PlayUrl;
        return StremioPlayUrlParser.IsMalformedMagnet(query)
            ? StremioSearchInputKind.MalformedMagnet
            : StremioSearchInputKind.Text;
    }

    /// <summary>
    /// Whether the query opens or plays something instead of searching. The
    /// suggestions close as soon as such a link is complete, so Enter starts
    /// it. A broken magnet is not one: it still gets suggestions.
    /// </summary>
    public static bool IsDirectRoute(string? text, bool allowQaProtocol) =>
        Classify(text, allowQaProtocol) is
            StremioSearchInputKind.ProtocolLink or StremioSearchInputKind.PlayUrl;
}
