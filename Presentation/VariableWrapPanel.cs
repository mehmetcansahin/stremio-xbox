using System;
using System.Collections.Generic;
using Stremio.Navigation;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Stremio.Presentation
{
    public sealed partial class VariableWrapPanel : Panel
    {
        public double HorizontalSpacing { get; set; }

        public double VerticalSpacing { get; set; }

        /// <summary>Centers each child vertically in its row, like a horizontal StackPanel.</summary>
        public bool CenterRowItems { get; set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            double availableWidth = double.IsInfinity(availableSize.Width)
                ? double.MaxValue
                : Math.Max(0, availableSize.Width);
            foreach (UIElement child in Children)
                child.Measure(new Size(availableWidth, availableSize.Height));

            WrapLayoutResult layout = Layout(availableWidth);
            return new Size(
                double.IsInfinity(availableSize.Width)
                    ? layout.Width
                    : Math.Min(layout.Width, availableSize.Width),
                layout.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            WrapLayoutResult layout = Layout(Math.Max(0, finalSize.Width));
            int index = 0;
            foreach (UIElement child in Children)
            {
                LayoutRect bounds = layout.Bounds[index++];
                child.Arrange(new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
            }

            return finalSize;
        }

        private WrapLayoutResult Layout(double availableWidth)
        {
            var sizes = new List<(double Width, double Height)>(Children.Count);
            foreach (UIElement child in Children)
                sizes.Add((child.DesiredSize.Width, child.DesiredSize.Height));
            return WrapLayout.Arrange(
                sizes,
                availableWidth,
                HorizontalSpacing,
                VerticalSpacing,
                CenterRowItems);
        }
    }
}
