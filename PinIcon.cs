using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WinBar
{
    /// <summary>
    /// The "keep shown" pin, drawn like an SF Symbol: a pushpin outline leaning over while off,
    /// a white pin standing upright on a blue disc while on.
    /// </summary>
    internal sealed class PinIcon : Grid
    {
        private static readonly Geometry PinShape = Geometry.Parse(
            "M5,1.6 L11,1.6 M6.2,1.6 L6.2,6.2 L4,9.2 L12,9.2 L9.8,6.2 L9.8,1.6 M8,9.2 L8,14.6");
        private static readonly Geometry PinFilled = Geometry.Parse(
            "M4.4,1 L11.6,1 Q12.2,1 12.2,1.6 Q12.2,2.2 11.6,2.2 L10.6,2.2 L10.6,5.9 L12.9,9 Q13.2,9.8 12.4,9.8 L8.7,9.8 L8.35,14.8 Q8,15.4 7.65,14.8 L7.3,9.8 L3.6,9.8 Q2.8,9.8 3.1,9 L5.4,5.9 L5.4,2.2 L4.4,2.2 Q3.8,2.2 3.8,1.6 Q3.8,1 4.4,1 Z");

        private readonly Ellipse _disc = new();
        private readonly Path _outline = new()
        {
            Data = PinShape, StrokeThickness = 1.4, Stretch = Stretch.None,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(45),
        };
        private readonly Path _filled = new()
        {
            Data = PinFilled, Stretch = Stretch.None, Fill = Brushes.White,
            Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };

        public PinIcon()
        {
            Width = Height = 26;
            _disc.SetResourceReference(Shape.FillProperty, "PinOffBg");
            _outline.SetResourceReference(Shape.StrokeProperty, "FgDim");
            Children.Add(_disc);
            Children.Add(_outline);
            Children.Add(_filled);
            Update();
        }

        public static readonly DependencyProperty IsPinnedProperty = DependencyProperty.Register(
            nameof(IsPinned), typeof(bool), typeof(PinIcon), new PropertyMetadata(false, (d, e) => ((PinIcon)d).Update()));

        public bool IsPinned
        {
            get => (bool)GetValue(IsPinnedProperty);
            set => SetValue(IsPinnedProperty, value);
        }

        private void Update()
        {
            _disc.SetResourceReference(Shape.FillProperty, IsPinned ? "Accent" : "PinOffBg");
            _outline.Visibility = IsPinned ? Visibility.Collapsed : Visibility.Visible;
            _filled.Visibility = IsPinned ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
