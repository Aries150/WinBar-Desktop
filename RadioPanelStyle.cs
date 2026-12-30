using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;

namespace WinBar
{
    // Common layout, actions and scroll treatment for the two wireless panels.
    internal static class RadioPanelStyle
    {
        internal static void ApplyPanelStyle(FrameworkElement panel)
        {
            // Action Blue for every control in here, the switch included.
            var blue = Frozen(0x00, 0x66, 0xCC);
            panel.Resources["Accent"] = blue;
            panel.Resources["Success"] = blue;
            panel.Resources["Link"] = Theme.Dark ? Frozen(0x29, 0x97, 0xFF) : blue;

            panel.Resources[typeof(ScrollBar)] = SlimScrollBar;
        }

        private static SolidColorBrush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        internal static T Res<T>(string key) => (T)Application.Current.FindResource(key);

        internal static TextBlock Text(string text, double size, bool strong = false, bool dim = false)
        {
            var t = new TextBlock { Style = Res<Style>(strong ? "LabelStrong" : "Label"), Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
            if (dim) t.Foreground = Res<Brush>("FgDim");
            return t;
        }

        internal static TextBlock Glyph(string text, double size) => new() { Style = Res<Style>("Glyph"), Text = text, FontSize = size };

        internal static Border Hairline(double above, double below) =>
            new() { Height = 1, Margin = new Thickness(0, above, 0, below), Background = Res<Brush>("Stroke") };

        internal static DockPanel Row(UIElement left, UIElement? middle, UIElement right)
        {
            var row = new DockPanel { LastChildFill = middle != null };
            DockPanel.SetDock(left, Dock.Left);
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(left);
            row.Children.Add(right);
            if (middle != null) row.Children.Add(middle);
            return row;
        }

        private static Style? _primary, _secondary, _link;
        internal static Style PrimaryPill => _primary ??= ButtonStyle("{DynamicResource Accent}", "{DynamicResource Accent}", "White", 16);
        internal static Style SecondaryPill => _secondary ??= ButtonStyle("Transparent", "{DynamicResource Link}", "{DynamicResource Link}", 16);
        internal static Style LinkStyle => _link ??= ButtonStyle("Transparent", "Transparent", "{DynamicResource Link}", 4);

        /// <summary>macOS scroller: a thin rounded thumb without track or arrows, gone when everything fits.</summary>
        private static Style? _slim;
        private static Style SlimScrollBar => _slim ??= (Style)XamlReader.Parse(
@"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ScrollBar'>
  <Setter Property='Width' Value='8'/>
  <Setter Property='MinWidth' Value='8'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
    <Grid Background='Transparent'>
      <Track x:Name='PART_Track' IsDirectionReversed='True'>
        <Track.Thumb><Thumb MinHeight='28'><Thumb.Template><ControlTemplate TargetType='Thumb'>
          <Grid Background='Transparent'><Border x:Name='Bar' Width='4' CornerRadius='2' HorizontalAlignment='Center' Background='{DynamicResource Track}'/></Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bar' Property='Width' Value='6'/><Setter TargetName='Bar' Property='CornerRadius' Value='3'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
      </Track>
    </Grid>
    <ControlTemplate.Triggers><Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0'/></Trigger></ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>
</Style>");

        private static Style ButtonStyle(string fill, string edge, string text, int padding) => (Style)XamlReader.Parse(
$@"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>
  <Setter Property='Focusable' Value='False'/>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='FontFamily' Value='{{DynamicResource UiFont}}'/>
  <Setter Property='FontSize' Value='14'/>
  <Setter Property='Foreground' Value='{text}'/>
  <Setter Property='VerticalAlignment' Value='Center'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
    <Border x:Name='Bd' Background='{fill}' BorderBrush='{edge}' BorderThickness='1' CornerRadius='16' Height='32' Padding='{padding},0' RenderTransformOrigin='0.5,0.5'>
      <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
    </Border>
    <ControlTemplate.Triggers>
      <Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='RenderTransform'><Setter.Value><ScaleTransform ScaleX='0.95' ScaleY='0.95'/></Setter.Value></Setter></Trigger>
      <Trigger Property='IsEnabled' Value='False'><Setter TargetName='Bd' Property='Opacity' Value='0.4'/></Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>
</Style>");
    }
}
