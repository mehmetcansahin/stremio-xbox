using System;

namespace Stremio.Navigation;

public readonly record struct ShellInsets(double Left, double Top, double Right, double Bottom);

public readonly record struct SettingsSectionNavigationLayout(
    double ColumnWidth,
    double ButtonWidth,
    double HorizontalPadding,
    double FontSize);

/// <summary>All dimensions are view pixels. RasterizationScale is diagnostic only.</summary>
public readonly record struct ShellLayoutContext(
    double Width,
    double Height,
    bool IsTelevision,
    double TextScaleFactor = 1,
    ShellInsets VisibleInsets = default,
    double RasterizationScale = 1);

public sealed record ShellLayoutMetrics(
    double Width,
    double Height,
    bool IsTelevision,
    double TextScaleFactor,
    ShellInsets SafeInsets)
{
    public bool Wide => Width > 1600;
    public bool Compact => IsTelevision || Width < 960;
    public bool FlexibleText => Compact || TextScaleFactor > 1;
    public bool PreviewVisible => Width >= 1200;
    public bool CalendarListVisible => Width > 1300;
    /// <summary>The rail's own width: its buttons, centred, and the focused route's label.</summary>
    public double NavigationRailWidth => IsTelevision ? 56 : Wide ? 96 : 84;
    /// <summary>
    /// TV: how far the rail reaches into the left safe inset, so its 24 px icons start on the TV-safe
    /// line rather than 16 px past it (half the rail's spare width plus the button's icon padding).
    /// </summary>
    public double NavigationSafeOverlap => IsTelevision ? Math.Min(SafeInsets.Left, (NavigationRailWidth - 24) / 2) : 0;
    /// <summary>The rail's share of the safe-area metric width, the content's left offset.</summary>
    public double NavigationWidth => NavigationRailWidth - NavigationSafeOverlap;
    public double NavigationButtonSize => IsTelevision ? 40 : Wide ? 77 : 68;
    // TV: a 40 px button over a gap that holds the focused route's label clear of the next icon.
    public double NavigationStep => IsTelevision ? 40 + Math.Ceiling(24 * TextScaleFactor) :
        Math.Max(Wide ? 93 : 81, NavigationButtonSize + 16 * (TextScaleFactor - 1));
    public double HeaderPadding => IsTelevision ? 16 : Wide ? 16 : 14;
    public double HeaderHeight => (IsTelevision ? 56 : Wide ? 88 : 77) +
        Math.Ceiling(24 * (TextScaleFactor - 1));
    /// <summary>The header's icon buttons (full screen, profile) and the TV media details back button.</summary>
    public const double HeaderButtonSize = 40;
    /// <summary>
    /// Top of a header button centred in the header band, which sits 2 px lower through its
    /// TranslateTransform. Media details, which has no band, puts its buttons on the same line.
    /// </summary>
    public double HeaderButtonTop => (HeaderHeight - HeaderButtonSize) / 2 + 2;
    public double SearchHeight => (IsTelevision ? 40 : Wide ? 52 : 46) +
        Math.Ceiling(24 * (TextScaleFactor - 1));
    public double HeaderActionsWidth => Wide && !IsTelevision ? 168 : 147;
    public double SearchWidth => Math.Max(0, Math.Min(Wide && !IsTelevision ? 480 : 420,
        Width - NavigationWidth - HeaderActionsWidth - 2 * HeaderPadding - 16));
    public double SearchLeadingWidth => Math.Max(0,
        (Width - NavigationWidth - SearchWidth - HeaderActionsWidth) / 2 - HeaderPadding);
    public double SuggestionsTop => HeaderHeight - (Wide && !IsTelevision ? 12 : 11);
    public double SuggestionsMaxHeight => Math.Max(40, Height - SuggestionsTop - 16);
    public double ContentPadding => IsTelevision ? 16 : Wide ? 24 : 21;
    public double PreviewWidth => PreviewVisible ? Wide ? 488 : 427 : 0;
    public double CalendarListWidth => CalendarListVisible ? Wide ? 320 : 280 : 0;
    public double SettingsNavigationWidth => Compact ? 160 : 272;
    public double SettingsFormWidth => Math.Max(0, Math.Min(490,
        Width - NavigationWidth - SettingsNavigationWidth - (IsTelevision ? 32 : 47)));
    /// <summary>StremioSettingsNavButtonStyle font size; section label words are measured at this size.</summary>
    public const double SettingsSectionLabelFontSize = 16;

    /// <summary>
    /// Sizes the Settings section list so its widest unbreakable label word fits on one line.
    /// The compact list grows only into width the form cannot use; the desktop list keeps the
    /// official 272 px column and widens the button inside it. The font shrinks only as a last resort.
    /// </summary>
    public SettingsSectionNavigationLayout SettingsSectionNavigation(double widestLabelWord)
    {
        double padding = Compact ? 12 : 28;
        double minimumButton = Compact ? 152 : 210;
        double maximumButton = Compact
            ? Math.Clamp(Width - NavigationWidth - 490 - (IsTelevision ? 32 : 47), 160, 240) - 8
            : 264;
        // Two extra pixels absorb layout rounding of the measured word.
        double word = double.IsFinite(widestLabelWord) && widestLabelWord > 0 ? Math.Ceiling(widestLabelWord) + 2 : 0;
        double button = Math.Clamp(word + 2 * padding, minimumButton, maximumButton);
        double text = button - 2 * padding;
        double fontSize = word <= text ? SettingsSectionLabelFontSize :
            Math.Max(.75 * SettingsSectionLabelFontSize, Math.Floor(SettingsSectionLabelFontSize * text / word * 10) / 10);
        return new(Compact ? button + 8 : SettingsNavigationWidth, button, padding, fontSize);
    }

    /// <summary>
    /// TV: the official 420 px stream panel once the metric width allows it (960×540 gives 864 × .49),
    /// so two-line titles and details fit; narrower TV viewports keep the details column at least 300 px.
    /// </summary>
    public double DetailsStreamWidth => IsTelevision ? Math.Clamp(Width * .49, 280, 420) : Compact ? 320 : 420;
    public double DetailsSeasonWidth => IsTelevision ? Math.Min(160 * TextScaleFactor, DetailsStreamWidth - 24 - 92) : Compact ? 88 : 190;
    /// <summary>Closed season picker room around its label: StremioDiscoverComboBoxStyle's 18 px side padding plus the template's 32 px drop-down glyph column.</summary>
    public const double DetailsSeasonPickerChrome = 18 + 18 + 32;
    /// <summary>The episode picker row inside the DetailsStreamsBorder padding, minus the two 46 px season action columns.</summary>
    public double DetailsSeasonMaximumWidth => Math.Max(DetailsSeasonWidth, DetailsStreamWidth - (Compact ? 24 : 46) - 92);

    /// <summary>
    /// Sizes the season column so the closed picker shows the longest season label of the open series in full.
    /// The reference width stays the minimum and the column grows only into the free space before the season
    /// actions, so the episode list below keeps its width. A label that still does not fit is trimmed at a word boundary.
    /// </summary>
    public double DetailsSeasonColumnWidth(double widestLabel)
    {
        // Two extra pixels absorb layout rounding of the measured label.
        double label = double.IsFinite(widestLabel) && widestLabel > 0 ? Math.Ceiling(widestLabel) + 2 : 0;
        return Math.Clamp(label + DetailsSeasonPickerChrome, DetailsSeasonWidth, DetailsSeasonMaximumWidth);
    }

    /// <summary>The addon card action buttons' side padding (Padding="14,4" in AddonCardTemplate).</summary>
    public const double AddonCardActionPadding = 14;
    public double AddonCardActionMinimumWidth => Compact ? 132 : 160;
    /// <summary>A quarter of the Addons content width, so the addon name and description keep most of the card.</summary>
    public double AddonCardActionMaximumWidth => Math.Max(AddonCardActionMinimumWidth,
        (Width - NavigationWidth - 2 * ContentPadding) / 4);

    /// <summary>
    /// Sizes the addon card Configure and Install/Uninstall buttons so the widest single word of any action label
    /// fits on one line; a word wider than the button breaks mid-word. Every card takes the same width, so the
    /// buttons stay aligned. The reference width stays the minimum.
    /// </summary>
    public double AddonCardActionWidth(double widestLabelWord)
    {
        // Two extra pixels absorb layout rounding of the measured word.
        double word = double.IsFinite(widestLabelWord) && widestLabelWord > 0 ? Math.Ceiling(widestLabelWord) + 2 : 0;
        return Math.Clamp(word + 2 * AddonCardActionPadding, AddonCardActionMinimumWidth, AddonCardActionMaximumWidth);
    }

    /// <summary>The card's action column: the buttons plus the reference gap to the description.</summary>
    public double AddonCardActionColumnWidth(double actionWidth) => actionWidth + (Compact ? 8 : 20);

    public double TelevisionStreamRowHeight => Math.Ceiling(48 * TextScaleFactor);
    public bool InlineStreamFilter => IsTelevision && TextScaleFactor <= 1.25;
    public double TelevisionPosterWidth => 112;
    public double TelevisionPosterHeight => 160;
    public double TelevisionPosterGap => 16;
    /// <summary>Two 14 px title lines (Plus Jakarta Sans typo metrics: 17.64 px each) under a 6 px gap.</summary>
    public double TelevisionTitleHeight => Math.Ceiling(44 * TextScaleFactor);
    /// <summary>TV: the card plus the list's 4 px top and bottom padding. The focus ring is drawn inside the poster.</summary>
    public double PosterRowHeight => IsTelevision ? TelevisionPosterHeight + TelevisionTitleHeight + 8 :
        278 + Math.Ceiling(48 * (TextScaleFactor - 1));
    /// <summary>The TV catalog area: the content width beside the rail, less the side padding.</summary>
    public double TelevisionCatalogWidth => Math.Max(0, Width - NavigationWidth - 2 * ContentPadding);
    public int TelevisionCatalogColumns => Math.Clamp((int)Math.Floor(
        TelevisionCatalogWidth / (TelevisionPosterWidth + TelevisionPosterGap)), 1, 6);
    /// <summary>
    /// TV poster grids (Discover, Search, Library) spread their columns over the catalog area, so
    /// the last poster ends on the header's right edge: at 16 px a 56 px strip stayed empty on the
    /// right (QA 567). Never under the row gap, and at most 32 px on wide views.
    /// </summary>
    public double TelevisionCatalogGap => TelevisionCatalogColumns < 2 ? TelevisionPosterGap :
        Math.Clamp(Math.Floor((TelevisionCatalogWidth - TelevisionCatalogColumns * TelevisionPosterWidth) /
            (TelevisionCatalogColumns - 1)), TelevisionPosterGap, 32);
    /// <summary>The grid's width, the last column's trailing gap included.</summary>
    public double TelevisionCatalogMaxWidth => TelevisionCatalogColumns * (TelevisionPosterWidth + TelevisionCatalogGap);
    public ShellInsets PlayerSafeInsets { get; init; } = SafeInsets;
    public double PlayerWidth => Width + SafeInsets.Left + SafeInsets.Right - PlayerSafeInsets.Left - PlayerSafeInsets.Right;
    public bool WrapPlayerControls => PlayerWidth < 900 || TextScaleFactor > 1.25;
    public string GridState => IsTelevision ? "TelevisionPosters" : Wide ? "WidePosters" :
        PreviewVisible ? "PreviewPosters" : "StandardPosters";
    public string DeviceState => IsTelevision ? "TelevisionLayout" : "DesktopLayout";
}

public static class ShellLayoutPolicy
{
    /// <summary>Scroll only as far as needed to expose a target within the safe part of a viewport.</summary>
    public static double FocusScrollOffset(double offset, double maximum, double start, double end,
        double safeStart, double safeEnd)
    {
        if (safeEnd <= safeStart || maximum <= 0)
            return offset;
        // Oversized targets align their leading edge once instead of oscillating between edges.
        double delta = end - start > safeEnd - safeStart || start < safeStart
            ? start - safeStart : Math.Max(0, end - safeEnd);
        return Math.Clamp(offset + delta, 0, maximum);
    }

    /// <summary>
    /// Poster grids (Discover, Search, Library) start the viewport at the focused row, so the
    /// tail of the row above never shows over it (QA 567). The row's top is taken in content
    /// coordinates, so the offset does not depend on a scroll still in flight.
    /// </summary>
    /// <param name="rowTop">The focused row's top within the scrolled content.</param>
    /// <param name="leadingInset">Room above the row: its focus ring and any safe inset over the viewport.</param>
    public static double RowScrollOffset(double rowTop, double maximum, double leadingInset) =>
        Math.Clamp(rowTop - leadingInset, 0, Math.Max(0, maximum));

    /// <summary>Constrain a normalized authored region without changing an already safe position.</summary>
    public static (double Start, double Length) ConstrainRegionAxis(double start, double length, double before, double after)
    {
        before = Math.Clamp(ValidInset(before), 0, .49);
        after = Math.Clamp(ValidInset(after), 0, .49);
        length = Math.Min(double.IsFinite(length) && length > 0 ? length : 1, 1 - before - after);
        return (Math.Clamp(double.IsFinite(start) ? start : 0, before, 1 - after - length), length);
    }

    public static bool TryResolve(ShellLayoutContext context, out ShellLayoutMetrics? metrics)
    {
        metrics = null;
        if (!double.IsFinite(context.Width) || !double.IsFinite(context.Height) ||
            context.Width <= 0 || context.Height <= 0)
            return false;

        double horizontal = context.IsTelevision ? context.Width * .05 : 0;
        double vertical = context.IsTelevision ? context.Height * .05 : 0;
        var safe = new ShellInsets(
            Math.Max(horizontal, ValidInset(context.VisibleInsets.Left)),
            Math.Max(vertical, ValidInset(context.VisibleInsets.Top)),
            Math.Max(horizontal, ValidInset(context.VisibleInsets.Right)),
            Math.Max(vertical, ValidInset(context.VisibleInsets.Bottom)));
        double width = context.Width - safe.Left - safe.Right;
        double height = context.Height - safe.Top - safe.Bottom;
        if (width <= 0 || height <= 0)
            return false;

        metrics = new ShellLayoutMetrics(width, height, context.IsTelevision,
            double.IsFinite(context.TextScaleFactor) ? Math.Clamp(context.TextScaleFactor, 1, 2.25) : 1,
            safe)
        {
            PlayerSafeInsets = context.IsTelevision ? new ShellInsets(
                PlayerInset(context.Width, context.VisibleInsets.Left),
                PlayerInset(context.Height, context.VisibleInsets.Top),
                PlayerInset(context.Width, context.VisibleInsets.Right),
                PlayerInset(context.Height, context.VisibleInsets.Bottom)) : safe,
        };
        return true;
    }

    private static double PlayerInset(double dimension, double visibleInset)
    {
        // The TV player uses a smaller margin instead of the standard 5% overscan inset.
        // Preserve platform exclusions larger than that default, independently per edge.
        double compact = Math.Max(12, Math.Ceiling(dimension * .02));
        double reported = ValidInset(visibleInset);
        return reported > dimension * .05 + .5 ? Math.Max(compact, reported) : compact;
    }

    /// <summary>
    /// Calendar cells and weekday header columns share this width. It is whole view pixels: a
    /// fractional width / 7 can leave ItemsWrapGrid room for only six cells in a row (919 px).
    /// </summary>
    public static (double Width, double Height) CalendarCellSize(double width, double height, double textScale)
        => (Math.Max(72, Math.Floor(width / 7)), Math.Max(108 + Math.Ceiling(32 * (textScale - 1)), height / 6));

    private static double ValidInset(double value) => double.IsFinite(value) ? Math.Max(0, value) : 0;
}
