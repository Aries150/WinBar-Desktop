using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WinBar.Tests;

// Offscreen chart fixtures. Documentation uses only the fixed samples below.
internal static class QuotaChartChecks
{
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 20, 14, 30, 0, DateTimeKind.Local));

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Quota card: " + message);
    }

    internal static void Run()
    {
        string appearance = Theme.Appearance;
        try
        {
            foreach (string theme in new[] { "light", "dark" })
            {
                Theme.Load(Application.Current, theme);
                QuotaView(theme);
            }
        }
        finally { Theme.Load(Application.Current, appearance); }
    }

    private static void Layout(FrameworkElement frame)
    {
        frame.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        frame.Arrange(new Rect(frame.DesiredSize));
        frame.UpdateLayout();
    }

    internal static void Save(FrameworkElement frame, string name, string? folder = null)
    {
        folder ??= Environment.GetEnvironmentVariable("WINBAR_TEST_UI");
        if (string.IsNullOrEmpty(folder)) return;
        Layout(frame);
        var visual = new DrawingVisual();
        var bounds = new Rect(frame.RenderSize);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Theme.Dark ? Color.FromRgb(38, 39, 43) : Color.FromRgb(245, 245, 247)), null, bounds);
            dc.DrawRectangle(new VisualBrush(frame), null, bounds);
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width * 1.5),
            (int)Math.Ceiling(bounds.Height * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(stream);
    }

    private static Border QuotaCard(CodexQuotaWidget widget) => new()
    {
        Width = 344, Padding = new Thickness(0, 4, 0, 3), Background = (Brush)Application.Current.FindResource("WidgetBg"),
        CornerRadius = new CornerRadius(18), Child = widget
    };

    // The optional local probe has its own output directory. Never mix real
    // balances into the synthetic screenshots used by the documentation.
    internal static void SaveLocalQuota(QuotaSnapshot sample, DateTimeOffset now, string folder)
    {
        var widget = new CodexQuotaWidget();
        var shell = QuotaCard(widget);
        foreach (var (button, name) in new[] { (widget.Week, "week"), (widget.Day, "day") })
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            widget.ShowSnapshot(sample, now);
            Layout(shell);
            Save(shell, "local-quota-" + name, folder);
        }
        if (sample.Days.Length == TokenDay.Month)
        {
            widget.TokenTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            widget.TokenMonth.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Save(shell, "local-tokens-month", folder);
        }
    }

    private static void QuotaView(string theme)
    {
        var now = Now.ToLocalTime();
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var start = now.AddDays(-2);
        var early = now.AddHours(-9);
        var q = new CodexQuotaWidget();
        var shell = QuotaCard(q);
        long[] counts = [
            890000, 0, 9180000, 17930000, 765400, 24810000, 16700000, 3040000, 0, 29100000,
            47050000, 33210000, 800000, 8100000, 16500000, 41900000, 30400000, 13000000, 780000, 0,
            10400000, 720000, 4860000, 18370000, 32560000, 44750000, 23981725, 9822000, 26400000, 31624800];
        var sample = new QuotaSnapshot([
            new(now.AddDays(-7), 10, start), new(now.AddDays(-6.6), 15, start), new(now.AddDays(-6.2), 33, start),
            new(now.AddDays(-5.3), 36, start), new(now.AddDays(-5), 52, start), new(now.AddDays(-4.2), 61, start),
            new(now.AddDays(-3.9), 73, start), new(now.AddDays(-3.2), 82, start), new(now.AddDays(-2.5), 92, start),
            new(start.AddHours(4), 3, start.AddDays(7)), new(start.AddHours(7), 12, start.AddDays(7)),
            new(start.AddHours(12), 19, start.AddDays(7)), new(start.AddHours(14), 28, start.AddDays(7)),
            new(now.AddHours(-24), 32, start.AddDays(7)), new(now.AddHours(-21), 44, start.AddDays(7)),
            new(now.AddHours(-19), 46, start.AddDays(7)), new(now.AddHours(-16), 60, start.AddDays(7)),
            new(early, 0, early.AddDays(7)), new(now.AddHours(-8), 3, early.AddDays(7)),
            new(now.AddHours(-7), 16, early.AddDays(7)), new(now.AddHours(-4), 20, early.AddDays(7)),
            new(now.AddHours(-3), 34, early.AddDays(7)), new(now.AddMinutes(-1), 42, early.AddDays(7))])
        {
            ArchiveIncluded = true, Days = counts.Select((n, i) => n == 0 ? new TokenDay(today.AddDays(i - 29)) :
                new TokenDay(today.AddDays(i - 29), n - 250000, n / 2, 250000, n, 235)).ToArray()
        };
        q.ShowSnapshot(sample, now);
        void Click(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout(shell); }
        Layout(shell);
        Check(q.ResetLegend.Visibility == Visibility.Visible && q.ResetCount.Text == "重置 2 次",
            "weekly legend should combine scheduled and early resets");
        Save(shell, theme + "-quota-week");
        double X(double fraction) => 35 + fraction * (q.Chart.ActualWidth - 40);
        void Inspect(double position, string name)
        {
            q.Chart.Inspect(position);
            Layout(shell);
            Check(q.Inspector.Visibility == Visibility.Visible && q.Balance.Visibility == Visibility.Hidden &&
                q.BadgeOffset.X >= 0 && q.BadgeOffset.X + q.Badge.ActualWidth <= q.Inspector.ActualWidth + .1,
                "inspector not visible or outside card");
            Save(shell, theme + "-" + name);
        }
        Inspect(X(1 - 5.3 / 7), "quota-hover");
        Check(q.ProbeValue.Text == "64%" && q.ProbeTime.Text == $"{now.AddDays(-5.3).LocalDateTime:M/d HH:mm}" &&
            q.ProbeLabel.Text == "剩余" && q.Remaining.Text == "58%", "hovered balance, date or current balance");
        q.ShowSnapshot(sample, now.AddSeconds(2));
        Check(q.ProbeValue.Text == "64%" && q.Inspector.Visibility == Visibility.Visible, "hover lost during refresh");
        q.Chart.Inspect(X(0));
        Check(q.ProbeValue.Text == "85%", "expired 7-day sample still selectable after refresh");
        q.ShowSnapshot(sample, now);
        Inspect(X(0), "quota-start");
        Check(q.ProbeValue.Text == "90%", "first reading");
        Inspect(X(1), "quota-end");
        Check(q.ProbeValue.Text == "58%", "last reading");
        Inspect(X(5d / 7), "quota-reset");
        Check(q.ProbeValue.Text == "8% → 97%" && q.ProbeLabel.Text == "按期重置", "reset inspection");
        q.Chart.ClearSelection();
        Check(q.Inspector.Visibility == Visibility.Collapsed && q.Balance.Visibility == Visibility.Visible, "hover did not clear");
        Click(q.Day);
        q.ShowSnapshot(sample, now);
        Layout(shell);
        Check(q.ResetCount.Text == "提前恢复", "day range still shows the earlier weekly reset");
        Save(shell, theme + "-quota-day");
        Inspect(X(.125), "quota-hover-day");
        Check(q.ProbeValue.Text == "56%", "24 hour point");
        Click(q.TokenTab);
        Check(q.Tokens.Visibility == Visibility.Visible && q.Chart.Visibility == Visibility.Collapsed &&
            q.Tokens.SelectedTotal == "31,624,800", "daily token view opened to today");
        Save(shell, theme + "-tokens");
        Click(q.TokenMonth);
        Check(q.Tokens.PeriodTotal.Contains(CodexTokenChart.Short(counts.Sum())) && q.Tokens.SelectedTotal == "31,624,800",
            "wrong monthly or daily total");
        Save(shell, theme + "-tokens-month");
        void Hover(UIElement element, RoutedEvent ev)
        {
            element.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = ev });
            Layout(shell);
        }
        Hover(q.Tokens.DayAt(10), Mouse.MouseEnterEvent);
        Check(q.Tokens.SelectedTotal == "47,050,000", "immediate heatmap reading");
        Save(shell, theme + "-tokens-hover");
        Hover(q.Tokens.DayAt(1), Mouse.MouseEnterEvent);
        Check(q.Tokens.SelectedTotal == "—", "missing usage fabricated");
        Hover((UIElement)q.Tokens.DayAt(1).Parent, Mouse.MouseLeaveEvent);
        Click(q.Tokens.DayAt(12));
        Check(q.Tokens.SelectedTotal == "800,000", "pin day");
        Hover(q.Tokens.DayAt(10), Mouse.MouseEnterEvent);
        Hover((UIElement)q.Tokens.DayAt(10).Parent, Mouse.MouseLeaveEvent);
        Check(q.Tokens.SelectedTotal == "800,000", "hover overwrote pin");
        Click(q.Tokens.DayAt(29));
        shell.Width = 176;
        Layout(shell);
        Save(shell, theme + "-tokens-month-narrow");
        Click(q.TokenWeek);
        Click(q.Tokens.DayAt(3));
        Check(q.Tokens.SelectedTotal == CodexTokenChart.Short(23981725), "select day");
        Layout(shell);
        Save(shell, theme + "-tokens-narrow");
        Click(q.QuotaTab);
        Check(q.Chart.Visibility == Visibility.Visible && q.Remaining.Text == "58%" &&
            q.ResetLegend.Visibility == Visibility.Collapsed &&
            System.Windows.Automation.AutomationProperties.GetItemStatus(q.Day) == "已选中", "balance and day range restored");
        Save(shell, theme + "-quota-narrow");
        Inspect(q.Chart.ActualWidth - 5, "quota-hover-narrow");
    }
}
