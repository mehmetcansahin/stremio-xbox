using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Stremio.Search;

public sealed record StremioLocalSearchItem(
    string Id,
    string Name,
    string Type,
    double? ImdbRating,
    long Popularity);

/// <summary>
/// Native Xbox autocomplete index for Cinemeta's official feed. Scoring keeps
/// the official local-search behavior that matters at the UI boundary: exact,
/// prefix, token-prefix, substring and typo-tolerant matches, with rating and
/// popularity used only as deterministic tie breakers.
/// </summary>
public sealed class StremioLocalSearchIndex
{
    private sealed record IndexedItem(
        StremioLocalSearchItem Item,
        string SearchName,
        string[] Words);

    private readonly IReadOnlyList<IndexedItem> items;

    private StremioLocalSearchIndex(IReadOnlyList<IndexedItem> items)
    {
        this.items = items;
    }

    public int Count => items.Count;

    public static StremioLocalSearchIndex Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new FormatException("The Cinemeta search feed must be an array.");

        var results = new List<IndexedItem>();
        foreach (JsonElement element in document.RootElement.EnumerateArray())
        {
            string id = Text(element, "id");
            string name = Text(element, "name");
            string type = Text(element, "type");
            if (id.Length == 0 || name.Length == 0 || type.Length == 0)
                continue;

            double? rating = Number(element, "imdbRating");
            long popularity = Integer(element, "popularity");
            string normalized = Normalize(name);
            results.Add(new IndexedItem(
                new StremioLocalSearchItem(id, name, type, rating, popularity),
                normalized,
                normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        }

        return new StremioLocalSearchIndex(results);
    }

    public IReadOnlyList<StremioLocalSearchItem> Search(
        string? query,
        int maxResults = 5)
    {
        string normalized = Normalize(query ?? string.Empty);
        if (normalized.Length < 2 || maxResults <= 0)
            return [];

        return items
            .Select(item => (item.Item, Score: Score(item, normalized)))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Item.ImdbRating ?? 0)
            .ThenByDescending(candidate => candidate.Item.Popularity)
            .ThenBy(candidate => candidate.Item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(maxResults)
            .Select(candidate => candidate.Item)
            .ToArray();
    }

    private static int Score(IndexedItem item, string query)
    {
        if (string.Equals(item.SearchName, query, StringComparison.Ordinal))
            return 1000;
        if (item.SearchName.StartsWith(query, StringComparison.Ordinal))
            return 800;
        if (item.Words.Any(word => word.StartsWith(query, StringComparison.Ordinal)))
            return 650;
        if (item.SearchName.Contains(query, StringComparison.Ordinal))
            return 500;

        int distance = LevenshteinDistance(item.SearchName, query, maxDistance: 2);
        return distance <= 2 ? 300 - distance * 40 : 0;
    }

    private static int LevenshteinDistance(
        string value,
        string query,
        int maxDistance)
    {
        if (Math.Abs(value.Length - query.Length) > maxDistance)
            return maxDistance + 1;

        int[] previous = Enumerable.Range(0, query.Length + 1).ToArray();
        int[] current = new int[query.Length + 1];
        for (int row = 1; row <= value.Length; row++)
        {
            current[0] = row;
            int rowMinimum = current[0];
            for (int column = 1; column <= query.Length; column++)
            {
                int substitution = previous[column - 1] +
                    (value[row - 1] == query[column - 1] ? 0 : 1);
                current[column] = Math.Min(
                    Math.Min(previous[column] + 1, current[column - 1] + 1),
                    substitution);
                rowMinimum = Math.Min(rowMinimum, current[column]);
            }
            if (rowMinimum > maxDistance)
                return maxDistance + 1;
            (previous, current) = (current, previous);
        }
        return previous[query.Length];
    }

    private static string Normalize(string value)
    {
        string decomposed = value.Trim().ToLowerInvariant().Normalize(
            NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        bool previousSpace = false;
        foreach (char character in decomposed)
        {
            string? compatibility = character switch
            {
                'ø' => "o",
                'ł' => "l",
                'ð' => "d",
                'þ' => "th",
                'æ' => "ae",
                'œ' => "oe",
                'ß' => "ss",
                _ => null,
            };
            if (compatibility is not null)
            {
                builder.Append(compatibility);
                previousSpace = false;
                continue;
            }
            if (CharUnicodeInfo.GetUnicodeCategory(character) ==
                UnicodeCategory.NonSpacingMark)
            {
                continue;
            }
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
                previousSpace = false;
            }
            else if (!previousSpace && builder.Length > 0)
            {
                builder.Append(' ');
                previousSpace = true;
            }
        }
        return builder.ToString().Trim();
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static double? Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number))
            return number is >= 0 and <= 10 ? number : null;
        if (value.ValueKind == JsonValueKind.String && double.TryParse(
                value.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out number))
        {
            return number is >= 0 and <= 10 ? number : null;
        }
        return null;
    }

    private static long Integer(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) &&
        value.TryGetInt64(out long number)
            ? Math.Max(0, number)
            : 0;
}
