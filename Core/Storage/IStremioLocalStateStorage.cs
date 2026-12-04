namespace Stremio.Storage;

/// <summary>
/// Where <see cref="StremioLocalStateStore"/> keeps its values: text files
/// that replaced a size-limited legacy settings value, and plain settings
/// values.
/// </summary>
internal interface IStremioLocalStateStorage
{
    /// <summary>
    /// Reads the file, or the legacy settings value it replaced; null when
    /// neither exists or both fail to read.
    /// </summary>
    string? TryRead(string fileName, string legacySettingsKey);

    /// <summary>
    /// Writes the file and drops the legacy settings value; false when the
    /// file could not be written.
    /// </summary>
    bool TryWrite(string fileName, string content, string legacySettingsKey);

    /// <summary>
    /// Writes the file, then removes the legacy settings value it replaced.
    /// Throws when either fails, so neither older copy can be read back.
    /// </summary>
    void Write(string fileName, string content, string legacySettingsKey);

    string? ReadSetting(string key);

    void WriteSetting(string key, string value);

    /// <summary>Removes the settings value; throws when it cannot.</summary>
    void RemoveSetting(string key);
}
