using Stremio.Storage;
using Windows.Storage;

namespace Stremio;

/// <summary>
/// Local state in the app's LocalFolder files and LocalSettings values.
/// </summary>
internal sealed class WindowsLocalStateStorage : IStremioLocalStateStorage
{
    public string? TryRead(string fileName, string legacySettingsKey) =>
        StremioLocalTextStore.TryRead(fileName, legacySettingsKey);

    public bool TryWrite(string fileName, string content, string legacySettingsKey) =>
        StremioLocalTextStore.TryWrite(fileName, content, legacySettingsKey);

    public void Write(string fileName, string content, string legacySettingsKey) =>
        StremioLocalTextStore.Write(fileName, content, legacySettingsKey);

    public string? ReadSetting(string key) =>
        ApplicationData.Current.LocalSettings.Values[key] as string;

    public void WriteSetting(string key, string value) =>
        ApplicationData.Current.LocalSettings.Values[key] = value;

    public void RemoveSetting(string key) =>
        ApplicationData.Current.LocalSettings.Values.Remove(key);
}
