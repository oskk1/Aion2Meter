using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace Aion2Meter
{
    /// <summary>
    /// Everything you might want to tweak, in one place. Change a value and rebuild.
    /// </summary>
    static class Settings
    {
        // ---- Window ---------------------------------------------------------------------------
        public static readonly bool RememberPosition = true;    // reopen where it was last closed / dragged to
        public const double WindowLeft = 60;          // start position on first run (or if the saved one is off-screen)
        public const double WindowTop = 60;
        public const double WindowWidth = 400;
        public const double TransparencyPercent = 25; // 0 = solid, 100 = invisible (capped at 90 so you can still see it)
        public const double TitleBarHeight = 20;

        // ---- Rows -----------------------------------------------------------------------------
        public const int MaxRows = 6;                 // players shown
        public const double RowHeight = 26;
        public const double RowGap = 3;               // space between rows
        public const double FooterHeight = 24;
        public static readonly double RowMoveSeconds = 0.25;    // slide time when players swap places (0 = jump instantly)

        public static readonly bool ShowClassIcons = true;      // class icon left of the name
        public const string IconFolder = "Icons";       // next to the exe: Gladiator.png, Templar.png, ...
        public const double ClassColourBrightness = 70;   // % of full class colour (100 = as listed in Theme, lower = darker)

        // ---- Fonts ----------------------------------------------------------------------------
        public const string FontFamily = "Segoe UI";
        public const double RowFontSize = 12;
        public const double FooterFontSize = 10.5;
        public const double TitleFontSize = 10.5;
        public const double ButtonFontSize = 10;
        public const double PadlockFontSize = 11;

        // ---- Timing ---------------------------------------------------------------------------
        public const int RefreshMs = 100;             // how often the overlay redraws
        public const double IdleResetSeconds = 5.0;   // no hits this long -> meter clears
        public const double IdleFreezeSeconds = 3.0;  // no hits this long -> fight clock stops
        public static readonly TimeSpan UnlockDwell = TimeSpan.FromSeconds(1);   // hover on padlock before it takes a click

        // ---- Hotkeys (always Ctrl+Alt+<key>) ---------------------------------------------------
        public const char HotkeyLock = 'L';
        public const char HotkeyReset = 'R';
        public const char HotkeyHide = 'H';

        // ---- Network --------------------------------------------------------------------------
        public const int DefaultPort = 13328;         // game server port (--port overrides it)
    }

    /// <summary>Colours. Hex is #RRGGBB (or #AARRGGBB with alpha).</summary>
    static class Theme
    {
        public static readonly Brush Panel = B("#10131A");        // row / footer background
        public static readonly Brush TitleBg = B("#1E222C");      // title bar
        public static readonly Brush Fg = B("#E8EAF0");           // main text
        public static readonly Brush Dim = B("#8B93A7");          // secondary text, buttons
        public static readonly Brush BarDefault = Bar("#3B6FD4");   // bar for an unknown class
        public static readonly Brush MeOutline = B("#FFB347");    // outline around your own row

        // padlock while locked: Dim = idle, Fg = Alt held, then these two while hovering it
        public static readonly Brush UnlockWait = B("#FFB347");   // hovering, wait
        public static readonly Brush UnlockReady = B("#5CD65C");  // click now to unlock

        // bar colour per class, keyed by the first two digits of a skill code
        // (toned down by Settings.ClassColourBrightness)
        public static readonly Dictionary<int, Brush> ClassBar = new Dictionary<int, Brush>
        {
            { 11, Bar("#4ECDC4") }, // Gladiator
            { 12, Bar("#4A90D9") }, // Templar
            { 13, Bar("#4CAF50") }, // Assassin
            { 14, Bar("#7CB342") }, // Ranger
            { 15, Bar("#7B1FA2") }, // Sorcerer
            { 16, Bar("#C2185B") }, // Spiritmaster
            { 17, Bar("#FFC107") }, // Cleric
            { 18, Bar("#FF9800") }, // Chanter
            { 19, Bar("#6A7078") }, // Brawler
        };

        static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

        static Brush B(string hex) => Frozen(C(hex));

        // class colour blended toward the panel background, so it keeps its hue but is less loud
        static Brush Bar(string hex)
        {
            double k = Math.Clamp(Settings.ClassColourBrightness, 0, 100) / 100.0;
            Color c = C(hex), bg = C("#10131A");      // same as Panel
            byte Mix(byte a, byte b) => (byte)Math.Round(b + (a - b) * k);
            return Frozen(Color.FromRgb(Mix(c.R, bg.R), Mix(c.G, bg.G), Mix(c.B, bg.B)));
        }

        static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
