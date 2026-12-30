using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.UI.Notifications.Management;

namespace WinBar.Tests;

internal static class ControlChecks
{
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        NotificationLogos();
        Notifications();
        Clipboard();
        DeviceDiscovery();
        Audio();
    }

    private static void NotificationLogos()
    {
        static BitmapSource? Logo(int size, Int32Rect ink)
        {
            var pixels = new byte[size * size * 4];
            for (int y = ink.Y; y < ink.Y + ink.Height; y++)
                for (int x = ink.X; x < ink.X + ink.Width; x++)
                    pixels[(y * size + x) * 4 + 3] = 255;
            using var png = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(size, size, 96, 96,
                PixelFormats.Bgra32, null, pixels, size * 4)));
            encoder.Save(png);
            png.Position = 0;
            return NotificationIcon.Decode(png);
        }

        var logo = Logo(300, new Int32Rect(102, 103, 96, 94));
        Check(logo is { IsFrozen: true, PixelWidth: 96, PixelHeight: 94 }, "Padded tile lost native logo pixels.");
        Check(Logo(32, new Int32Rect(0, 0, 32, 32)) is { PixelWidth: 32, PixelHeight: 32 }, "Full-bleed icon cropped.");
        Check(Logo(64, new Int32Rect(3, 5, 50, 25)) is { PixelWidth: 50, PixelHeight: 25 }, "Offset logo stretched.");
        Check(Logo(64, default) == null, "A transparent asset hid the fallback initial.");

        var item = new NotificationFeed.Item(1, "Example", null, "", "", DateTimeOffset.UnixEpoch, logo);
        var image = NotificationWidget.AppIcon(item);
        var cell = new Grid { Children = { image } };
        cell.Measure(new Size(38, NotificationWidget.RowH));
        cell.Arrange(new Rect(0, 0, 38, NotificationWidget.RowH));
        Check(image is Image { Stretch: Stretch.Uniform } && image.DesiredSize.Width == 38 &&
            NotificationWidget.RowH == 50, "Larger logo changed the text offset or row height.");
        var rendered = new RenderTargetBitmap(57, 75, 144, 144, PixelFormats.Pbgra32);
        rendered.Render(cell);
        var result = new byte[57 * 75 * 4];
        rendered.CopyPixels(result, 57 * 4, 0);
        int visible = 0;
        for (int x = 0; x < 57; x++)
            if (result[(37 * 57 + x) * 4 + 3] >= 128) visible++;
        Check(visible >= 43 && visible <= 46, $"Expected a 30 DIP logo at 150% scaling, got {visible} pixels.");
    }

    private static void Notifications()
    {
        // Test the same snapshot and revocation path without subscribing to Windows.
        var first = new NotificationFeed.Raw(7, "demo", "Title", "before", DateTimeOffset.UnixEpoch);
        Check(NotificationFeed.AcceptAccess(UserNotificationListenerAccessStatus.Allowed), "Access was refused.");
        NotificationFeed.ApplySnapshot(new() { first });
        var original = NotificationFeed.Items;
        NotificationFeed.ApplySnapshot(new() { first });
        Check(ReferenceEquals(original, NotificationFeed.Items), "An unchanged notification was rebuilt.");
        NotificationFeed.ApplySnapshot(new() { first with { Body = "after" } });
        Check(NotificationFeed.Items[0].Body == "after", "An edit with the same notification id was dropped.");
        App.Config.GroupNotifications = true;
        NotificationFeed.ApplySnapshot([first, first with { Id = 8 }, first with { Id = 9, Aumid = "other" }]);
        var widget = new NotificationWidget(_ => { });
        const System.Reflection.BindingFlags members = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        typeof(NotificationWidget).GetMethod("Rebuild", members)!.Invoke(widget, null);
        var list = (StackPanel)typeof(NotificationWidget).GetField("_list", members)!.GetValue(widget)!;
        Check(list.Children.Count == 2 && list.Children[0] is Button, "notification grouping");
        ((Button)list.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(list.Children.Count == 4, "notification expand");
        App.Config.GroupNotifications = false;
        foreach (var access in new[] { UserNotificationListenerAccessStatus.Denied, UserNotificationListenerAccessStatus.Unspecified })
        {
            Check(!NotificationFeed.AcceptAccess(access), "Unconfirmed notification permission was accepted.");
            NotificationFeed.ApplySnapshot(new() { first });
            Check(NotificationFeed.Items.Count == 0 && NotificationFeed.Status == NotificationFeed.State.Denied,
                "Revoked notification content was retained or accepted again.");
        }
        Check(NotificationFeed.AcceptAccess(UserNotificationListenerAccessStatus.Allowed), "Re-granting notification access failed.");
        NotificationFeed.ApplySnapshot(new() { first });
        Check(NotificationFeed.Items.Count == 1, "Notifications failed to resume after authorization.");
        NotificationFeed.Unsubscribe(() => { });
        NotificationFeed.ApplySnapshot(new() { first });
        Check(NotificationFeed.Items.Count == 0 && NotificationFeed.Status == NotificationFeed.State.Starting,
            "The last widget left notification text cached.");
    }

    private static void Clipboard()
    {
        Check(ClipboardHistory.Preview("  hello   \n  world  ", 20) == "hello world" &&
            ClipboardHistory.Preview("abc🪟def", 4) == "abc…", "short Unicode labels");
        ClipboardHistory.Clear();
        string copy = new string('x', 20_000) + "完整结尾";
        ClipboardHistory.Record(copy);
        Check(ClipboardHistory.Items[0] == copy, "A long copy was truncated.");
        ClipboardHistory.Record(new string('y', ClipboardHistory.MaxChars + 1));
        Check(ClipboardHistory.LastCopyTooLarge && ClipboardHistory.Items.Count == 1 && ClipboardHistory.Items[0] == copy,
            "Oversize clipboard text must be skipped in full.");
        string full = new('z', ClipboardHistory.MaxChars);
        ClipboardHistory.Record(full);
        Check(!ClipboardHistory.LastCopyTooLarge && ClipboardHistory.Items.Count == 1 && ClipboardHistory.Items[0] == full,
            "Clipboard budget failed to evict older entries.");
        for (int i = 0; i <= ClipboardHistory.MaxItems; i++) ClipboardHistory.Record(i.ToString());
        Check(ClipboardHistory.Items.Count == ClipboardHistory.MaxItems && ClipboardHistory.Items[^1] == "1",
            "Clipboard entry limit failed.");
        ClipboardHistory.Clear();
        static ClipboardImage Sample(int n, int w = 3, int h = 2)
        {
            var pixels = new byte[w * h * 4];
            pixels[0] = (byte)n;
            pixels[3] = 128;
            return new ClipboardImage(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4));
        }
        Check(ClipboardImage.Fits(3840, 2160) && !ClipboardImage.Fits(7680, 4320) &&
            !ClipboardImage.Fits(int.MaxValue, int.MaxValue), "pixel allocation limit");
        ClipboardHistory.Record("keep");
        for (int i = 0; i <= ClipboardImage.Limit; ++i) ClipboardHistory.RecordEntry(new(null, Sample(i)));
        var image = ClipboardHistory.Timeline[0].Image!;
        ClipboardHistory.RecordEntry(new(null, Sample(ClipboardImage.Limit)));
        Check(ClipboardHistory.Timeline.Count == 7 && ClipboardHistory.Timeline[^1].Text == "keep" &&
            !ClipboardHistory.Timeline[^2].Image!.Same(Sample(0)) && image.Preview.IsFrozen, "image eviction and dedup");
        var bitmap = image.Restore();
        using var encoded = ClipboardImage.Encode(bitmap);
        Check(image.Same(ClipboardImage.DecodePng(encoded)), "detached PNG round trip with alpha");
        Check(Task.Run(() =>
        {
            using var output = ClipboardImage.Encode(image.Restore());
            return image.Same(ClipboardImage.DecodePng(output));
        }).GetAwaiter().GetResult(), "background PNG encoding and decoding");
        Check(ClipboardHistory.Excluded(ClipboardImage.ForClipboard(bitmap, encoded)), "restored image excluded");
        var confidential = new DataObject();
        confidential.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]), false);
        Check(ClipboardHistory.Excluded(confidential), "private clipboard");
        ClipboardHistory.RecordEntry(new(null, Sample(1, 3000, 2200)));
        ClipboardHistory.RecordEntry(new(null, Sample(2, 3000, 2200)));
        Check(ClipboardHistory.Timeline.Count == 2 && ClipboardHistory.Timeline[0].Image!.Width == 3000, "pixel budget");
        App.Config.ClipboardImages = false;
        ClipboardHistory.ClearImages();
        ClipboardHistory.RecordEntry(new(null, image));
        Check(ClipboardHistory.Timeline.Count == 1 && ClipboardHistory.Timeline[0].Text == "keep", "independent image switch");
        App.Config.ClipboardImages = true;
        App.Config.PresentationPrivacy = true;
        ClipboardHistory.RecordEntry(new(null, image));
        Check(ClipboardHistory.Timeline.Count == 1, "presentation privacy");
        App.Config.PresentationPrivacy = false;
        ClipboardHistory.Clear();
    }

    private static void DeviceDiscovery()
    {
        int calls = 0, detached = 0;
        var first = new TaskCompletionSource<object?>();
        var good = new object();
        var cache = new DeviceLookup<object>(() => ++calls == 1 ? first.Task : Task.FromResult<object?>(good), _ => detached++);
        var pending = cache.GetAsync();
        Check(ReferenceEquals(pending, cache.GetAsync()) && calls == 1, "Overlapping device lookups were not shared.");
        first.SetResult(null);
        Check(cache.GetAsync().Result == good && cache.GetAsync().Result == good && calls == 2,
            "Device lookup cached a transient failure or failed to reuse a success.");
        cache.Invalidate(new object());
        Check(cache.Current == good, "A stale device invalidated the replacement.");
        cache.Invalidate(good);
        Check(cache.Current == null && detached == 1 && cache.GetAsync().Result == good && calls == 3,
            "A removed device retained subscriptions or blocked rediscovery.");
    }

    private static void Audio()
    {
        foreach (int v in new[] { 0, 1, 50, 100 })
            Check(!AudioController.UnmuteOnVolumeChange(true, v), "Changing microphone gain would unmute it.");
        Check(AudioController.UnmuteOnVolumeChange(false, 50) && !AudioController.UnmuteOnVolumeChange(false, 0),
            "Speaker gain behavior changed.");
        Guid id = Guid.NewGuid();
        var headset = new Bluetooth.Device(id, "Headset", "Audio.Headset", false, "classic", null, null);
        var battery = new Bluetooth.Device(id, "Battery", "", true, null, "LE", null);
        var merged = Bluetooth.MergePaired(headset, battery);
        Check(!merged.Connected && merged.LeId == "LE" && merged.CanDisconnectOnLogin,
            "The battery link was mistaken for audio.");
        Check(Bluetooth.MergePaired(battery, headset with { Connected = true }).Connected, "Classic connection was lost.");
        Check(Bluetooth.MergePaired(headset with { Category = "Mouse" }, battery).Connected,
            "A dual-mode peripheral lost its valid LE connection.");
    }
}
