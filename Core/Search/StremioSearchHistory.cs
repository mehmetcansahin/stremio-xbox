using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Search;

/// <summary>
/// Local equivalent of stremio-core's SearchHistoryBucket. Entries are unique
/// by query and ordered by their latest search timestamp.
/// </summary>
public sealed class StremioSearchHistory
{
    private const int MaximumEntries = 100;
    private readonly Dictionary<string, DateTimeOffset> items =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Recent(int count = 8) => items
        .OrderByDescending(item => item.Value)
        .ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
        .Take(Math.Max(0, count))
        .Select(item => item.Key)
        .ToArray();

    public void Record(string query, DateTimeOffset timestamp)
    {
        string normalized = query.Trim();
        if (normalized.Length == 0)
            return;
        items[normalized] = timestamp;
        foreach (string stale in items
            .OrderByDescending(item => item.Value)
            .Skip(MaximumEntries)
            .Select(item => item.Key)
            .ToArray())
        {
            items.Remove(stale);
        }
    }

    public void Clear() => items.Clear();

    public string Serialize() => string.Join(
        "\n",
        items.OrderByDescending(item => item.Value).Select(item =>
            item.Value.ToUnixTimeMilliseconds().ToString(
                System.Globalization.CultureInfo.InvariantCulture) +
            "|" + Uri.EscapeDataString(item.Key)));

    public static StremioSearchHistory Parse(string? serialized)
    {
        var history = new StremioSearchHistory();
        if (string.IsNullOrWhiteSpace(serialized))
            return history;
        foreach (string line in serialized.Split(
            '\n',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separator = line.IndexOf('|');
            if (separator <= 0 ||
                !long.TryParse(
                    line.AsSpan(0, separator),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out long unixMilliseconds))
            {
                continue;
            }
            try
            {
                history.Record(
                    Uri.UnescapeDataString(line[(separator + 1)..]),
                    DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds));
            }
            catch (ArgumentOutOfRangeException)
            {
            }
            catch (UriFormatException)
            {
            }
        }
        return history;
    }
}
