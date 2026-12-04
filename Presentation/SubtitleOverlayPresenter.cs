using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Stremio.Playback;
using Stremio.Settings;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Hosting;
using Windows.UI.Xaml.Media;

namespace Stremio.Presentation;

/// <summary>
/// Presents text subtitles in player coordinates, independently of the video's
/// aspect ratio. All methods must be called on the host's UI thread.
/// </summary>
public sealed class SubtitleOverlayPresenter : IDisposable
{
    private readonly Grid _host;
    private readonly Compositor _compositor;
    private readonly StackPanel _top;
    private readonly StackPanel _bottom;
    private readonly Dictionary<string, CueView> _views = new(StringComparer.Ordinal);
    private SubtitlePresentationSnapshot? _snapshot;
    private SubtitleLayoutMetrics? _layout;
    private Color _foregroundColor;
    private Color _backgroundColor;
    private Color _outlineColor;
    private bool _shadowEnabled;
    private bool _outlineEnabled;
    private bool _bold;
    private bool _disposed;

    public SubtitleOverlayPresenter(Grid host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        _host.IsHitTestVisible = false;
        _host.AllowFocusOnInteraction = false;
        _top = CreateStack(VerticalAlignment.Top);
        _bottom = CreateStack(VerticalAlignment.Bottom);
        _host.Children.Add(_top);
        _host.Children.Add(_bottom);
        _top.SizeChanged += OnTopSizeChanged;
    }

    /// <summary>
    /// Raised after top-positioned cues are laid out with a new size,
    /// including when the last one goes away.
    /// </summary>
    public event EventHandler? TopCuesSizeChanged;

    /// <summary>
    /// Where top-positioned cues are drawn, in host coordinates. Returns false
    /// while none are shown.
    /// </summary>
    public bool TryGetTopCueBand(out double top, out double height)
    {
        top = _top.Margin.Top;
        height = _top.Children.Count > 0 ? _top.ActualHeight : 0;
        return !_disposed && height > 0;
    }

    public void Update(
        SubtitlePresentationSnapshot snapshot,
        SubtitleLayoutMetrics layout,
        string foreground,
        string background,
        string outline,
        bool shadowEnabled = true,
        bool outlineEnabled = true,
        bool bold = false)
    {
        if (_disposed)
            return;

        Color foregroundColor = ParseColor(foreground, StremioSubtitleColor.White);
        Color backgroundColor = ParseColor(background, StremioSubtitleColor.Transparent);
        Color outlineColor = ParseColor(outline, StremioSubtitleColor.Black);
        // MainPage may call Update from LayoutUpdated. An unchanged update must
        // not set dependency properties and trigger another layout pass.
        if (_layout == layout && _foregroundColor.Equals(foregroundColor) &&
            _backgroundColor.Equals(backgroundColor) && _outlineColor.Equals(outlineColor) &&
            _shadowEnabled == shadowEnabled && _outlineEnabled == outlineEnabled && _bold == bold &&
            SnapshotsEqual(_snapshot, snapshot))
            return;

        _snapshot = snapshot;
        _layout = layout;
        _foregroundColor = foregroundColor;
        _backgroundColor = backgroundColor;
        _outlineColor = outlineColor;
        _shadowEnabled = shadowEnabled;
        _outlineEnabled = outlineEnabled;
        _bold = bold;
        Thickness margin = new(
            layout.Insets.Left, layout.Insets.Top,
            layout.Insets.Right, layout.Insets.Bottom);
        _top.Margin = margin;
        _bottom.Margin = margin;
        _top.MaxWidth = layout.MaxTextWidth;
        _bottom.MaxWidth = layout.MaxTextWidth;

        var remaining = new HashSet<string>(StringComparer.Ordinal);
        var top = new List<UIElement>();
        var bottom = new List<UIElement>();
        if (!snapshot.Cues.IsDefaultOrEmpty)
        {
            foreach (SubtitleCuePresentation cue in snapshot.Cues
                .OrderBy(cue => cue.StartTime)
                .ThenBy(cue => cue.Id, StringComparer.Ordinal))
            {
                if (!remaining.Add(cue.Id))
                    continue;

                if (!_views.TryGetValue(cue.Id, out CueView? view))
                {
                    view = new CueView(_compositor);
                    _views.Add(cue.Id, view);
                }

                view.Update(cue, layout, foregroundColor, backgroundColor, outlineColor,
                    shadowEnabled, outlineEnabled, bold);
                (cue.IsTop ? top : bottom).Add(view.Element);
            }
        }

        // Detach both panels before moving a cue between the upper and lower
        // region; XAML does not allow an element to have two parents.
        if (!HasSameChildren(_top, top) || !HasSameChildren(_bottom, bottom))
        {
            _top.Children.Clear();
            _bottom.Children.Clear();
            foreach (UIElement element in top)
                _top.Children.Add(element);
            foreach (UIElement element in bottom)
                _bottom.Children.Add(element);
        }

        foreach (string id in _views.Keys.Where(id => !remaining.Contains(id)).ToArray())
        {
            _views[id].Dispose();
            _views.Remove(id);
        }
    }

    public void Clear()
    {
        _snapshot = null;
        _layout = null;
        if (_top.Children.Count > 0)
            _top.Children.Clear();
        if (_bottom.Children.Count > 0)
            _bottom.Children.Clear();
        foreach (CueView view in _views.Values)
            view.Dispose();
        _views.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _top.SizeChanged -= OnTopSizeChanged;
        Clear();
        _host.Children.Remove(_top);
        _host.Children.Remove(_bottom);
    }

    private void OnTopSizeChanged(object sender, SizeChangedEventArgs args) =>
        TopCuesSizeChanged?.Invoke(this, EventArgs.Empty);

    private static StackPanel CreateStack(VerticalAlignment alignment)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = alignment,
            IsHitTestVisible = false,
            AllowFocusOnInteraction = false
        };
        AutomationProperties.SetAccessibilityView(stack, AccessibilityView.Raw);
        return stack;
    }

    private static bool HasSameChildren(StackPanel panel, List<UIElement> children)
    {
        if (panel.Children.Count != children.Count)
            return false;
        for (int index = 0; index < children.Count; index++)
        {
            if (!ReferenceEquals(panel.Children[index], children[index]))
                return false;
        }
        return true;
    }

    private static Color ParseColor(string value, StremioSubtitleColor fallback)
    {
        StremioSubtitleColor color = StremioSubtitleColor.TryParse(value, out var parsed)
            ? parsed
            : fallback;
        return Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue);
    }

    private static bool SnapshotsEqual(
        SubtitlePresentationSnapshot? previous,
        SubtitlePresentationSnapshot current)
    {
        if (ReferenceEquals(previous, current))
            return true;
        if (previous is null)
            return false;
        if (previous.Cues.IsDefaultOrEmpty || current.Cues.IsDefaultOrEmpty)
            return previous.Cues.IsDefaultOrEmpty && current.Cues.IsDefaultOrEmpty;
        if (previous.Cues.Length != current.Cues.Length)
            return false;
        for (int index = 0; index < previous.Cues.Length; index++)
        {
            SubtitleCuePresentation first = previous.Cues[index];
            SubtitleCuePresentation second = current.Cues[index];
            if (first.Id != second.Id || first.IsTop != second.IsTop ||
                first.StartTime != second.StartTime || !RunsEqual(first, second))
                return false;
        }
        return true;
    }

    private static bool RunsEqual(SubtitleCuePresentation previous, SubtitleCuePresentation current)
    {
        if (previous.Runs.IsDefaultOrEmpty || current.Runs.IsDefaultOrEmpty)
            return previous.Runs.IsDefaultOrEmpty && current.Runs.IsDefaultOrEmpty;
        return previous.Runs.SequenceEqual(current.Runs);
    }

    private sealed class CueView : IDisposable
    {
        private readonly Grid _effectsHost;
        private readonly TextBlock _text;
        private readonly SolidColorBrush _foreground = new();
        private readonly SolidColorBrush _background = new();
        private readonly ContainerVisual _effects;
        private readonly SpriteVisual _shadowVisual;
        private readonly DropShadow _shadow;
        private readonly CompositionColorBrush _outlineColor;
        private readonly CompositionMaskBrush _outlineBrush;
        private readonly SpriteVisual[] _outlineVisuals = new SpriteVisual[8];
        private CompositionBrush? _alphaMask;
        private SubtitleCuePresentation? _cue;
        private bool _disposed;

        public Border Element { get; }

        public CueView(Compositor compositor)
        {
            _effectsHost = new Grid { IsHitTestVisible = false };
            _text = new TextBlock
            {
                FontFamily = new FontFamily("Arial"),
                FontWeight = FontWeights.Normal,
                FontStyle = FontStyle.Normal,
                Foreground = _foreground,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.None,
                MaxLines = 0,
                IsTextScaleFactorEnabled = false,
                IsTextSelectionEnabled = false,
                IsColorFontEnabled = false,
                IsHitTestVisible = false,
                AllowFocusOnInteraction = false
            };
            var content = new Grid { IsHitTestVisible = false };
            content.Children.Add(_effectsHost);
            content.Children.Add(_text);
            // TextBlock has no Background property. This border follows only
            // the measured text extent, never the full player/stack width.
            Element = new Border
            {
                Child = content,
                Background = _background,
                HorizontalAlignment = HorizontalAlignment.Center,
                IsHitTestVisible = false,
                AllowFocusOnInteraction = false
            };
            AutomationProperties.SetAccessibilityView(Element, AccessibilityView.Raw);
            AutomationProperties.SetAccessibilityView(content, AccessibilityView.Raw);
            AutomationProperties.SetAccessibilityView(_effectsHost, AccessibilityView.Raw);
            AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Off);

            _effects = compositor.CreateContainerVisual();
            // Both siblings use the same Grid coordinates. Follow the actual
            // text visual rather than a separately sampled ActualWidth and an
            // assumed (0, 0) origin: centered/wrapped cues can change both their
            // size and their layout offset within one composition update.
            Visual textVisual = ElementCompositionPreview.GetElementVisual(_text);
            Visual effectsHostVisual = ElementCompositionPreview.GetElementVisual(_effectsHost);
            using (ExpressionAnimation size = compositor.CreateExpressionAnimation("textVisual.Size"))
            {
                size.SetReferenceParameter("textVisual", textVisual);
                _effects.StartAnimation("Size", size);
            }
            using (ExpressionAnimation offset = compositor.CreateExpressionAnimation(
                "textVisual.Offset - effectsHostVisual.Offset"))
            {
                offset.SetReferenceParameter("textVisual", textVisual);
                offset.SetReferenceParameter("effectsHostVisual", effectsHostVisual);
                _effects.StartAnimation("Offset", offset);
            }
            _shadow = compositor.CreateDropShadow();
            _shadow.Offset = Vector3.Zero;
            _shadow.Opacity = .7f;
            _shadowVisual = compositor.CreateSpriteVisual();
            _shadowVisual.RelativeSizeAdjustment = Vector2.One;
            _shadowVisual.Shadow = _shadow;
            _effects.Children.InsertAtBottom(_shadowVisual);
            _outlineColor = compositor.CreateColorBrush();
            _outlineBrush = compositor.CreateMaskBrush();
            _outlineBrush.Source = _outlineColor;
            for (int index = 0; index < _outlineVisuals.Length; index++)
            {
                SpriteVisual visual = compositor.CreateSpriteVisual();
                visual.RelativeSizeAdjustment = Vector2.One;
                visual.Brush = _outlineBrush;
                _outlineVisuals[index] = visual;
                _effects.Children.InsertAtTop(visual);
            }
            // Child visuals draw above XAML children, so attach them to a
            // separate sibling behind the text, rather than to the text itself.
            ElementCompositionPreview.SetElementChildVisual(_effectsHost, _effects);
            _text.SizeChanged += OnTextSizeChanged;
            _text.Loaded += OnTextLoaded;
        }

        public void Update(
            SubtitleCuePresentation cue,
            SubtitleLayoutMetrics layout,
            Color foreground,
            Color background,
            Color outline,
            bool shadowEnabled,
            bool outlineEnabled,
            bool bold)
        {
            bool textChanged = _cue is null || !RunsEqual(_cue, cue);
            _cue = cue;
            _foreground.Color = foreground;
            _background.Color = background;
            _outlineColor.Color = outline;
            _shadow.Color = outline;
            _shadow.BlurRadius = (float)layout.ShadowBlurRadius;
            _shadowVisual.IsVisible = shadowEnabled;
            _text.FontSize = layout.FontSize;
            // Runs without their own <b> inherit this weight, so the setting needs no text rebuild.
            _text.FontWeight = bold ? FontWeights.Bold : FontWeights.Normal;
            _text.MaxWidth = layout.MaxTextWidth;
            Element.MaxWidth = layout.MaxTextWidth;
            Element.Padding = background.A > 0
                ? new Thickness(layout.FontSize * .18, layout.FontSize * .08,
                    layout.FontSize * .18, layout.FontSize * .08)
                : new Thickness(0);

            for (int index = 0; index < _outlineVisuals.Length; index++)
            {
                double angle = index * Math.PI / 4;
                _outlineVisuals[index].Offset = new Vector3(
                    (float)(Math.Cos(angle) * layout.OutlineThickness),
                    (float)(Math.Sin(angle) * layout.OutlineThickness), 0);
                _outlineVisuals[index].IsVisible = outlineEnabled && layout.OutlineThickness > 0;
            }

            if (textChanged)
            {
                _text.Inlines.Clear();
                if (!cue.Runs.IsDefaultOrEmpty)
                {
                    foreach (SubtitleTextRun run in cue.Runs)
                    {
                        var inline = new Run
                        {
                            Text = run.Text,
                            FontStyle = run.Italic ? FontStyle.Italic : FontStyle.Normal
                        };
                        if (run.Bold)
                            inline.FontWeight = FontWeights.Bold;
                        _text.Inlines.Add(inline);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _text.SizeChanged -= OnTextSizeChanged;
            _text.Loaded -= OnTextLoaded;
            ElementCompositionPreview.SetElementChildVisual(_effectsHost, null);
            _effects.Children.RemoveAll();
            foreach (SpriteVisual visual in _outlineVisuals)
                visual.Dispose();
            _shadowVisual.Dispose();
            _shadow.Mask = null;
            _shadow.Dispose();
            _outlineBrush.Mask = null;
            _outlineBrush.Source = null;
            _outlineBrush.Dispose();
            _outlineColor.Dispose();
            // GetAlphaMask returns a brush maintained by XAML. Detach our
            // references rather than closing a resource still owned by TextBlock.
            _alphaMask = null;
            _effects.StopAnimation("Size");
            _effects.StopAnimation("Offset");
            _effects.Dispose();
        }

        private void OnTextSizeChanged(object sender, SizeChangedEventArgs args) => EnsureMask();

        private void OnTextLoaded(object sender, RoutedEventArgs args) => EnsureMask();

        private void EnsureMask()
        {
            if (_disposed || _alphaMask is not null ||
                _text.ActualWidth <= 0 || _text.ActualHeight <= 0)
                return;

            // The XAML-owned alpha surface follows text and formatting changes.
            // Retain its brush while this TextBlock lives. Composition bindings
            // keep all effect bounds in sync with the source, including resizes
            // and same-size text replacement, without a second layout callback.
            _alphaMask = _text.GetAlphaMask();
            _outlineBrush.Mask = _alphaMask;
            _shadow.Mask = _alphaMask;
        }
    }
}
