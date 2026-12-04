using System;
using Stremio.Navigation;

namespace Stremio.Playback;

/// <summary>
/// All dimensions use the full player host's view pixels. ControlsTop is the measured
/// top of visible timeline/buttons in those coordinates, or null when hidden.
/// </summary>
public readonly record struct SubtitleLayoutContext(
    double Width,
    double Height,
    ShellInsets SafeInsets,
    int SizePercent = 100,
    double TextScaleFactor = 1,
    double? ControlsTop = null);

public sealed record SubtitleLayoutMetrics(
    double FontSize,
    double OutlineThickness,
    double ShadowBlurRadius,
    ShellInsets Insets,
    double MaxTextWidth);

public static class SubtitleLayoutPolicy
{
    /// <summary>
    /// Returns false while the host has no usable subtitle area. Text content is never
    /// truncated, limited to two lines, or shrunk to compensate for excluded geometry.
    /// </summary>
    public static bool TryResolve(SubtitleLayoutContext context, out SubtitleLayoutMetrics? metrics)
    {
        metrics = null;
        if (!double.IsFinite(context.Width) || !double.IsFinite(context.Height) ||
            context.Width <= 0 || context.Height <= 0)
            return false;

        double accessibility = double.IsFinite(context.TextScaleFactor)
            ? Math.Clamp(context.TextScaleFactor, 1, 2.25) : 1;
        double size = context.SizePercent switch
        {
            80 => .8,
            120 => 1.2,
            _ => 1,
        };
        double viewportScale = context.Height / 1080;
        double textScale = viewportScale * size * accessibility;
        double fontSize = 44 * textScale;
        double blur = 3 * textScale;

        // Reserve the greater horizontal exclusion on both edges, so the text stays
        // centered in the screen rather than shifting toward the smaller safe inset.
        double horizontal = Math.Max(context.Width * .1,
            Math.Max(ValidInset(context.SafeInsets.Left), ValidInset(context.SafeInsets.Right)));
        double top = Math.Max(context.Height * .05, ValidInset(context.SafeInsets.Top));
        double bottom = Math.Max(context.Height * .05, ValidInset(context.SafeInsets.Bottom));
        if (context.ControlsTop is double controlsTop && double.IsFinite(controlsTop))
        {
            double controlsGap = 16 * viewportScale * accessibility;
            bottom = Math.Max(bottom,
                context.Height - Math.Clamp(controlsTop, 0, context.Height) + controlsGap);
        }

        double width = context.Width - horizontal - horizontal;
        double height = context.Height - top - bottom;
        if (!double.IsFinite(width) || !double.IsFinite(height) ||
            !double.IsFinite(fontSize) || !double.IsFinite(blur) ||
            width <= 0 || height <= 0 || fontSize <= 0 || textScale <= 0)
            return false;

        metrics = new SubtitleLayoutMetrics(fontSize, textScale, blur,
            new ShellInsets(horizontal, top, horizontal, bottom), width);
        return true;
    }

    private static double ValidInset(double value) => double.IsFinite(value) ? Math.Max(0, value) : 0;
}
