using System;
using System.Diagnostics;
using Stremio.Storage;
using Windows.Storage;

namespace Stremio;

internal static class StremioLocalTextStore
{
    public static string? TryRead(string fileName, string legacySettingsKey)
    {
        try
        {
            string? stored = AtomicTextFileStore.Read(
                ApplicationData.Current.LocalFolder.Path,
                fileName);
            if (stored is not null)
                return stored;
        }
        catch (Exception exception)
        {
            Debug.WriteLine(exception);
        }

        try
        {
            string? legacy = ApplicationData.Current.LocalSettings.Values[
                legacySettingsKey] as string;
            if (legacy is not null)
                _ = TryWrite(fileName, legacy);
            return legacy;
        }
        catch (Exception exception)
        {
            Debug.WriteLine(exception);
            return null;
        }
    }

    /// <summary>
    /// Writes the file, then drops the size-limited legacy LocalSettings value
    /// it replaces, so stale state cannot be restored over newer data or
    /// outlive a sign-out.
    /// </summary>
    public static bool TryWrite(string fileName, string content, string legacySettingsKey)
    {
        if (!TryWrite(fileName, content))
            return false;
        try
        {
            ApplicationData.Current.LocalSettings.Values.Remove(legacySettingsKey);
        }
        catch (Exception exception)
        {
            Debug.WriteLine(exception);
        }
        return true;
    }

    /// <summary>
    /// Writes the file, then drops the legacy LocalSettings value it
    /// replaces. Throws when either fails: an account's removal must not
    /// report its data cleared while a copy of it can still be read back.
    /// </summary>
    public static void Write(string fileName, string content, string legacySettingsKey)
    {
        AtomicTextFileStore.Write(
            ApplicationData.Current.LocalFolder.Path,
            fileName,
            content);
        ApplicationData.Current.LocalSettings.Values.Remove(legacySettingsKey);
    }

    public static bool TryWrite(string fileName, string content)
    {
        try
        {
            AtomicTextFileStore.Write(
                ApplicationData.Current.LocalFolder.Path,
                fileName,
                content);
            return true;
        }
        catch (Exception exception)
        {
            Debug.WriteLine(exception);
            return false;
        }
    }
}
