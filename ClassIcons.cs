using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Aion2Meter
{
    /// <summary>
    /// Class icons for the rows. Put a PNG per class in the Icons folder next to the exe, named after the
    /// class (Gladiator.png, Templar.png, ...). A class with no PNG gets a small round badge with its
    /// first two letters instead.
    /// </summary>
    static class ClassIcons
    {
        /// <summary>Class code (first two digits of a skill code) -> name, also the PNG file name.</summary>
        public static readonly Dictionary<int, string> Names = new Dictionary<int, string>
        {
            { 11, "Gladiator" }, { 12, "Templar" }, { 13, "Assassin" }, { 14, "Ranger" }, { 15, "Sorcerer" },
            { 16, "Spiritmaster" }, { 17, "Cleric" }, { 18, "Chanter" }, { 19, "Brawler" },
        };

        static readonly string Folder = Path.Combine(AppContext.BaseDirectory, Settings.IconFolder);
        static readonly Dictionary<int, ImageSource> cache = new Dictionary<int, ImageSource>();   // null = no PNG
        static readonly Typeface BadgeFont = new Typeface(new FontFamily(Settings.FontFamily),
            FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        /// <summary>Draw the icon for class <paramref name="cls"/> in a square at (x, y) of side <paramref name="size"/>.</summary>
        public static void Draw(DrawingContext dc, int cls, double x, double y, double size, double pixelsPerDip)
        {
            var img = Image(cls);
            if (img != null)
            {
                dc.DrawImage(img, new Rect(x, y, size, size));
                return;
            }

            // fallback badge: dark circle + two letters ("?" for an unknown class)
            var centre = new Point(x + size / 2, y + size / 2);
            dc.DrawEllipse(Theme.Panel, new Pen(Theme.Dim, 1), centre, size / 2 - 0.5, size / 2 - 0.5);
            string letters = Names.TryGetValue(cls, out string n) ? n.Substring(0, 2) : "?";
            var t = new FormattedText(letters, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                      BadgeFont, size * 0.45, Theme.Fg, pixelsPerDip);
            dc.DrawText(t, new Point(centre.X - t.Width / 2, centre.Y - t.Height / 2));
        }

        static ImageSource Image(int cls)
        {
            if (cache.TryGetValue(cls, out var img)) return img;
            img = null;
            try
            {
                string file = Names.TryGetValue(cls, out string n) ? Path.Combine(Folder, n + ".png") : null;
                if (file != null && File.Exists(file))
                {
                    var b = new BitmapImage();
                    b.BeginInit();
                    b.UriSource = new Uri(file);
                    b.CacheOption = BitmapCacheOption.OnLoad;   // read now, don't keep the file open
                    b.DecodePixelWidth = 64;
                    b.EndInit();
                    b.Freeze();
                    img = b;
                }
            }
            catch (Exception) { }                               // broken PNG: use the badge
            cache[cls] = img;
            return img;
        }
    }
}
