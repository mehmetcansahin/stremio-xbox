namespace Stremio.Settings;

public static class StremioVersionInfo
{
    public static string FormatPackageVersion(
        ushort major,
        ushort minor,
        ushort build,
        ushort revision) =>
        $"{major}.{minor}.{build}.{revision}";

    public static string GetBuildIdentifier(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
            return "local";

        string trimmed = informationalVersion.Trim();
        int metadataSeparator = trimmed.IndexOf('+');
        if (metadataSeparator >= 0 && metadataSeparator < trimmed.Length - 1)
        {
            string metadata = trimmed[(metadataSeparator + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(metadata))
                return metadata;
        }

        return trimmed;
    }
}
