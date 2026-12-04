using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Addons;

namespace Stremio.Playback;

/// <summary>
/// Mirrors Stremio Core's next-stream rule: episode continuity is valid only
/// inside the same addon transport and behaviorHints.bingeGroup.
/// </summary>
public static class StremioAutoPlayStreamSelector
{
    /// <param name="currentStreamProviderKey">
    /// The playing stream's <see cref="AddonDescriptor.StreamProviderKey"/>:
    /// two installations of one addon keep their own streams.
    /// </param>
    public static AddonStreamResult? Select(
        IReadOnlyList<AddonStreamResult> candidates,
        string? currentStreamProviderKey,
        string? currentBingeGroup)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (string.IsNullOrWhiteSpace(currentStreamProviderKey) ||
            string.IsNullOrWhiteSpace(currentBingeGroup))
        {
            return null;
        }

        return candidates.FirstOrDefault(candidate =>
            string.Equals(
                candidate.Addon.StreamProviderKey,
                currentStreamProviderKey,
                StringComparison.Ordinal) &&
            string.Equals(
                candidate.Stream.BingeGroup,
                currentBingeGroup,
                StringComparison.Ordinal));
    }
}
