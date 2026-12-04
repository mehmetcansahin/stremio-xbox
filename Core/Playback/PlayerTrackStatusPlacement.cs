using System;

namespace Stremio.Playback;

/// <summary>
/// Keeps the LB/RB track label clear of top-positioned subtitle cues (WebVTT
/// line:0%, forced and sign cues). The label keeps its usual top-centre spot
/// unless those cues cover it, then sits just below them. All values share
/// the player host's view pixels.
/// </summary>
public static class PlayerTrackStatusPlacement
{
    /// <summary>
    /// The label's top edge. topCuesHeight is 0 while no top cue is shown;
    /// a hostHeight of 0 or less leaves the label unclamped.
    /// </summary>
    public static double ResolveTop(
        double defaultTop,
        double statusHeight,
        double hostHeight,
        double topCuesTop,
        double topCuesHeight,
        double gap)
    {
        if (!double.IsFinite(defaultTop))
            return 0;
        if (!double.IsFinite(topCuesTop) || !double.IsFinite(topCuesHeight) ||
            topCuesHeight <= 0)
        {
            return defaultTop;
        }

        double height = double.IsFinite(statusHeight) ? Math.Max(0, statusHeight) : 0;
        double cuesBottom = topCuesTop + topCuesHeight;
        if (cuesBottom <= defaultTop || topCuesTop >= defaultTop + height)
            return defaultTop;

        double below = cuesBottom + (double.IsFinite(gap) ? Math.Max(0, gap) : 0);
        if (double.IsFinite(hostHeight) && hostHeight > 0)
            below = Math.Min(below, hostHeight - height);
        return Math.Max(defaultTop, below);
    }
}
