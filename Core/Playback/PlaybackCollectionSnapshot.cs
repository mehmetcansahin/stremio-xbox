using System;
using System.Collections.Generic;

namespace Stremio.Playback;

/// <summary>
/// Takes an index-based snapshot of a WinRT vector without using its mutable
/// enumerator. Remote timed-text sources can append tracks and cues while their
/// resolution callbacks are still being dispatched.
/// </summary>
internal static class PlaybackCollectionSnapshot
{
    public static IReadOnlyList<T> Capture<T>(
        Func<int> getCount,
        Func<int, T> getItem)
    {
        ArgumentNullException.ThrowIfNull(getCount);
        ArgumentNullException.ThrowIfNull(getItem);

        int count;
        try
        {
            count = Math.Max(0, getCount());
        }
        catch (Exception exception) when (IsRecoverableMutation(exception))
        {
            return [];
        }

        var result = new List<T>(count);
        for (int index = 0; index < count; index++)
        {
            try
            {
                result.Add(getItem(index));
            }
            catch (Exception exception) when (IsRecoverableMutation(exception))
            {
                break;
            }
        }
        return result;
    }

    public static bool IsRecoverableMutation(Exception exception) =>
        exception is ArgumentException or InvalidOperationException or
            System.Runtime.InteropServices.COMException;
}
