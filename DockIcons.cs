using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace WinBar
{
    /// <summary>
    /// Dock icons, made the way established docks make them (Seelen UI's icon extractor, Plank's renderer):
    /// <list type="bullet">
    /// <item>the largest source there is: the shell's 256 px "jumbo" icon, or for Store apps the logo PNG
    /// from the package, preferring targetsize-256 and the unplated (transparent) variant, as the shell's
    /// own answer for them is a small plated logo in a big empty square;</item>
    /// <item>the transparent margin each app draws around its symbol is cropped off;</item>
    /// <item>every app then sits on the same rounded tile, so circles, squares and odd shapes don't mix:
    /// an icon that is itself a full square (opaque over its inner 80 %) fills the tile and is clipped to
    /// its corners; anything else is drawn on a light plate with 15 % padding;</item>
    /// <item>a soft shadow under the tile, baked in once instead of an effect redrawn every frame.</item>
    /// </list>
    /// The result is one bitmap per app, cached.
    /// </summary>
    internal static class DockIcons
    {
        private const int Tile = 256;                 // tile edge in the baked bitmap
        private const int Margin = 16;                // room for the shadow around it
        public const double Canvas = Tile + 2 * Margin;
        private const double Radius = Tile * 0.225;   // the iOS/macOS squircle's share
        private const double Padding = 0.15;          // plate inset for non-square icons (Seelen's value)

        private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Icon for a file, shortcut or <c>shell:AppsFolder\AUMID</c> path.</summary>
        public static ImageSource? Get(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            lock (Cache) if (Cache.TryGetValue(path, out var hit)) return hit;
            BitmapSource? src = null;
            const string apps = @"shell:AppsFolder\";
            if (path.StartsWith(apps, StringComparison.OrdinalIgnoreCase)) src = StoreLogo(path[apps.Length..]);
            src ??= IconHelper.Get(path, 256) as BitmapSource;
            var img = Make(src);
            if (img != null) lock (Cache) Cache[path] = img;
            return img;
        }

        /// <summary>A packaged app by AUMID.</summary>
        public static ImageSource? ForApp(string aumid) => Get(@"shell:AppsFolder\" + aumid);

        /// <summary>An icon from elsewhere (a window's own icon), put on the same tile.</summary>
        public static ImageSource? From(ImageSource? icon) => Make(icon as BitmapSource) ?? icon;

        #region Store app logos

        private static readonly string[] Sizes =
        {
            ".targetsize-256", ".targetsize-96", ".targetsize-64", ".targetsize-48",
            ".scale-400", ".scale-200", ".scale-150", ".scale-125", ".scale-100",
        };

        private static BitmapSource? StoreLogo(string aumid)
        {
            try
            {
                var info = Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(aumid);
                string dir = info.Package.InstalledPath;
                var doc = XDocument.Load(Path.Combine(dir, "AppxManifest.xml"));
                var app = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Application" && (string?)e.Attribute("Id") == info.Id);
                var visual = app?.Descendants().FirstOrDefault(e => e.Name.LocalName == "VisualElements");
                var candidates = new[]
                {
                    (string?)visual?.Attribute("Square44x44Logo"),
                    (string?)visual?.Attribute("Square150x150Logo"),
                    doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Logo")?.Value,
                };
                foreach (var rel in candidates)
                {
                    if (string.IsNullOrEmpty(rel)) continue;
                    if (BestAsset(Path.Combine(dir, rel)) is { } file) return Load(file);
                }
            }
            catch (Exception ex) { Config.Log($"Store logo {aumid}: {ex.Message}"); }
            return null;
        }

        /// <summary>The largest variant of a manifest image, transparent ("unplated") ones first.</summary>
        private static string? BestAsset(string logo)
        {
            string? folder = Path.GetDirectoryName(logo);
            string stem = Path.GetFileNameWithoutExtension(logo), ext = Path.GetExtension(logo);
            if (folder == null || !Directory.Exists(folder)) return null;
            foreach (var size in Sizes)
                foreach (var form in new[] { "_altform-lightunplated", "_altform-unplated", "" })
                {
                    string f = Path.Combine(folder, stem + size + form + ext);
                    if (File.Exists(f)) return f;
                }
            return File.Exists(logo) ? logo : null;
        }

        private static BitmapSource? Load(string file)
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.UriSource = new Uri(file);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }

        #endregion

        #region Tile

        private static BitmapSource? Make(BitmapSource? src)
        {
            if (src == null) return null;
            try
            {
                var (crop, square) = Crop(src);
                if (crop == null) return null;

                var clip = new RectangleGeometry(new Rect(0, 0, Tile, Tile), Radius, Radius);
                var tile = new Grid { Width = Tile, Height = Tile };
                // The shadow: a blurred copy of the tile's shape, a little below it (Plank draws one per icon).
                var shadow = new Border
                {
                    Width = Tile, Height = Tile, CornerRadius = new CornerRadius(Radius), Background = Brushes.Black, Opacity = 0.28,
                    Effect = new BlurEffect { Radius = 14, KernelType = KernelType.Gaussian }, RenderTransform = new TranslateTransform(0, 5),
                };
                var image = new Image { Source = crop, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Fant);
                if (square)
                {
                    // Up to 5 % off square: keep its proportions (no squashing), clip to the tile's corners.
                    image.Stretch = Stretch.UniformToFill;
                    image.Clip = clip;
                    tile.Children.Add(image);
                }
                else
                {
                    var plate = new LinearGradientBrush(Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xE8, 0xEB, 0xF0), 90);
                    tile.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(Radius), Background = plate,
                        BorderBrush = new SolidColorBrush(Color.FromArgb(0x1C, 0, 0, 0)), BorderThickness = new Thickness(1.5),
                    });
                    image.Margin = new Thickness(Tile * Padding);
                    tile.Children.Add(image);
                }
                // A faint light rim on top, like the inner stroke on Plank's and macOS's tiles.
                tile.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(Radius), BorderThickness = new Thickness(1.5),
                    BorderBrush = new LinearGradientBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90),
                });

                var root = new Grid { Width = Canvas, Height = Canvas, Children = { shadow, tile } };
                shadow.HorizontalAlignment = tile.HorizontalAlignment = HorizontalAlignment.Center;
                shadow.VerticalAlignment = tile.VerticalAlignment = VerticalAlignment.Center;
                root.Measure(new Size(Canvas, Canvas));
                root.Arrange(new Rect(0, 0, Canvas, Canvas));
                root.UpdateLayout();
                var rtb = new RenderTargetBitmap((int)Canvas, (int)Canvas, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(root);
                rtb.Freeze();
                return rtb;
            }
            catch (Exception ex) { Config.Log("Dock icon: " + ex.Message); return null; }
        }

        /// <summary>
        /// Cuts off the transparent margin; also tells whether the icon is a full tile of its own
        /// (nearly square, and opaque over the middle 80 % — Seelen's test).
        /// </summary>
        private static (BitmapSource? Crop, bool Square) Crop(BitmapSource src)
        {
            var conv = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
            var px = new byte[stride * h];
            conv.CopyPixels(px, stride, 0);
            byte A(int x, int y) => px[y * stride + x * 4 + 3];

            // An app without a 256 px icon comes back from the shell as its small icon in the middle of a
            // faint grey frame along the edge of the canvas. Look inside the frame, or it would be "the icon".
            int skip = 0;
            if (w >= 128 && h == w)
            {
                int ring = 0, faint = 0, inside = 0;
                for (int i = 0; i < w; i++)
                    foreach (var (x, y) in new[] { (i, 0), (i, 1), (i, h - 1), (i, h - 2), (0, i), (1, i), (w - 1, i), (w - 2, i) })
                    {
                        ring++;
                        byte a = A(x, y);
                        if (a > 0 && a < 160) faint++;
                    }
                for (int i = 8; i < w - 8; i++)
                    if (A(i, 8) > 0 || A(i, h - 9) > 0 || A(8, i) > 0 || A(w - 9, i) > 0) inside++;
                if (faint > ring / 2 && inside == 0) skip = 8;
            }

            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = skip; y < h - skip; y++)
                for (int x = skip; x < w - skip; x++)
                    if (A(x, y) > 8)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
            if (maxX < 0) return (null, false);
            int bw = maxX - minX + 1, bh = maxY - minY + 1;

            bool square = Math.Abs((double)bw / bh - 1) <= 0.05;
            int mx = (int)(bw * 0.1), my = (int)(bh * 0.1);
            for (int y = minY + my; square && y <= maxY - my; y++)
                for (int x = minX + mx; x <= maxX - mx; x++)
                    if (A(x, y) < 250) { square = false; break; }

            var crop = new CroppedBitmap(conv, new Int32Rect(minX, minY, bw, bh));
            crop.Freeze();
            return (crop, square);
        }

        #endregion
    }
}
