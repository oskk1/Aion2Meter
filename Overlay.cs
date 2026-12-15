using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Aion2Meter
{
    /// <summary>Draws the ranked rows and the status footer.</summary>
    sealed class MeterView : FrameworkElement
    {
        const double RowH = Settings.RowHeight, FootH = Settings.FooterHeight;
        const int MaxRows = Settings.MaxRows;
        static readonly Typeface Reg = new Typeface(Settings.FontFamily);
        static readonly Typeface Bold = new Typeface(new FontFamily(Settings.FontFamily), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        /// <summary>Height of the rows + footer area.</summary>
        public const double TotalHeight = MaxRows * RowH + FootH;

        List<MeterRow> rows = new List<MeterRow>();
        string footer = "";
        Func<int, bool> isMe = k => false;

        public MeterView(Func<int, bool> isMe)
        {
            this.isMe = isMe;
            Width = Settings.WindowWidth;
            Height = TotalHeight;
        }

        public void Set(List<MeterRow> r, string f)
        {
            rows = r;
            footer = f;
            StartAnimating();
            InvalidateVisual();
        }

        // ---- row slide when ranks change ------------------------------------------------------
        readonly Dictionary<int, double> shownY = new Dictionary<int, double>();   // player key -> y drawn at
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        double lastFrame;
        bool animating;

        double TargetY(int key)
        {
            for (int i = 0; i < Math.Min(MaxRows, rows.Count); i++)
                if (rows[i].Key == key) return i * RowH;
            return double.NaN;
        }

        void StartAnimating()
        {
            if (animating || Settings.RowMoveSeconds <= 0) return;
            animating = true;
            lastFrame = clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnFrame;
        }

        void OnFrame(object sender, EventArgs e)
        {
            double now = clock.Elapsed.TotalSeconds, dt = now - lastFrame;
            lastFrame = now;
            double step = 1 - Math.Exp(-dt / (Settings.RowMoveSeconds / 4));   // ~98 % there after RowMoveSeconds

            bool moving = false;
            foreach (int key in new List<int>(shownY.Keys))
            {
                double target = TargetY(key);
                if (double.IsNaN(target)) { shownY.Remove(key); continue; }    // dropped off the list
                double y = shownY[key];
                if (Math.Abs(target - y) < 0.5) { shownY[key] = target; continue; }
                shownY[key] = y + (target - y) * step;
                moving = true;
            }

            InvalidateVisual();
            if (!moving)
            {
                CompositionTarget.Rendering -= OnFrame;
                animating = false;
            }
        }

        double RowY(MeterRow row, int rank)
        {
            if (Settings.RowMoveSeconds <= 0) return rank * RowH;
            if (!shownY.TryGetValue(row.Key, out double y)) shownY[row.Key] = y = rank * RowH;   // new rows appear in place
            return y;
        }

        static string Fmt(double n)
        {
            if (n >= 1e9) return (n / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + "B";
            if (n >= 1e6) return (n / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + "M";
            if (n >= 1e3) return (n / 1e3).ToString("0.0", CultureInfo.InvariantCulture) + "K";
            return n.ToString("0", CultureInfo.InvariantCulture);
        }

        FormattedText Ft(string s, double size, bool bold, Brush brush) =>
            new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                              bold ? Bold : Reg, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth > 0 ? ActualWidth : Settings.WindowWidth;

            if (rows.Count == 0)
            {
                dc.DrawRectangle(Theme.Panel, null, new Rect(0, 0, w, 60));
                var t = Ft("Waiting for combat...", Settings.RowFontSize, false, Theme.Dim);
                dc.DrawText(t, new Point((w - t.Width) / 2, 30 - t.Height / 2));
            }

            double top = rows.Count > 0 && rows[0].Total > 0 ? rows[0].Total : 1;
            for (int i = 0; i < Math.Min(MaxRows, rows.Count); i++)
            {
                var row = rows[i];
                double y = RowY(row, i);
                double h = RowH - Settings.RowGap;
                double mid = y + h / 2;

                dc.DrawRectangle(Theme.Panel, null, new Rect(0, y, w, h));
                Brush bar;
                if (!Theme.ClassBar.TryGetValue(row.Cls, out bar)) bar = Theme.BarDefault;
                dc.DrawRectangle(bar, null, new Rect(0, y, w * row.Total / top, h));
                if (isMe(row.Key))
                    dc.DrawRectangle(null, new Pen(Theme.MeOutline, 1), new Rect(0.5, y + 0.5, w - 1, h - 1));

                double nameX = 8;
                if (Settings.ShowClassIcons)
                {
                    double s = h - 4;                                  // icon square, 2 px margin top and bottom
                    ClassIcons.Draw(dc, row.Cls, 5, mid - s / 2, s, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                    nameX = 5 + s + 6;
                }
                var name = Ft(row.Label, Settings.RowFontSize, true, Theme.Fg);
                dc.DrawText(name, new Point(nameX, mid - name.Height / 2));

                var stats = Ft(Fmt(row.Dps) + "/s   " + Fmt(row.Total) + "   " +
                               (row.Pct * 100).ToString("0", CultureInfo.InvariantCulture) + "%",
                               Settings.RowFontSize, false, Theme.Fg);
                dc.DrawText(stats, new Point(w - 8 - stats.Width, mid - stats.Height / 2));
            }

            double fy = MaxRows * RowH;
            dc.DrawRectangle(Theme.Panel, null, new Rect(0, fy, w, FootH));
            var f = Ft(footer, Settings.FooterFontSize, false, Theme.Dim);
            dc.DrawText(f, new Point(8, fy + FootH / 2 - f.Height / 2));
        }
    }

    /// <summary>Where the meter opens / is remembered (stored in SavedSettings).</summary>
    static class SavedPosition
    {
        public static Point Load()
        {
            var fallback = new Point(Settings.WindowLeft, Settings.WindowTop);
            var s = SavedSettings.Current;
            if (!Settings.RememberPosition || s.WindowLeft == null || s.WindowTop == null) return fallback;
            double x = s.WindowLeft.Value, y = s.WindowTop.Value;

            // the title bar must still be on a screen (e.g. a monitor was unplugged since)
            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                                  SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            return screen.Contains(new Point(x + 40, y + Settings.TitleBarHeight / 2)) ? new Point(x, y) : fallback;
        }

        public static void Save(double left, double top)
        {
            if (!Settings.RememberPosition || double.IsNaN(left) || double.IsNaN(top)) return;
            var s = SavedSettings.Current;
            s.WindowLeft = Math.Round(left);
            s.WindowTop = Math.Round(top);
            s.Save();
        }
    }

    /// <summary>
    /// Invisible little window over the padlock while the meter is locked. Click-through except while armed
    /// (Alt held), so an Alt+click lands on our own window instead of on the game.
    /// </summary>
    sealed class UnlockHotspot : Window
    {
        IntPtr hwnd = IntPtr.Zero;
        bool? clickThrough;
        public event Action Clicked;

        /// <summary>Is the cursor over this window right now (screen pixels, works while click-through)?</summary>
        public bool CursorOver()
        {
            if (hwnd == IntPtr.Zero || !IsVisible) return false;
            if (!Native.GetCursorPos(out var p) || !Native.GetWindowRect(hwnd, out var r)) return false;
            return p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
        }

        public UnlockHotspot()
        {
            Title = "Aion2 DPS - unlock hotspot";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));   // alpha 1: invisible but still hit-testable
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            Cursor = Cursors.Hand;
            SourceInitialized += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                bool want = clickThrough ?? true;
                clickThrough = null;
                SetClickThrough(want);
            };
            MouseLeftButtonDown += (s, e) => { Clicked?.Invoke(); e.Handled = true; };
        }

        public void SetClickThrough(bool on)
        {
            if (hwnd == IntPtr.Zero) { clickThrough = on; return; }
            if (clickThrough == on) return;
            clickThrough = on;
            int style = Native.GetWindowLong(hwnd, -20);
            style |= 0x08000000 | 0x00000080;                       // NOACTIVATE | TOOLWINDOW
            if (on) style |= 0x00000020;                             // TRANSPARENT
            else style &= ~0x00000020;
            Native.SetWindowLong(hwnd, -20, style);
        }
    }

    /// <summary>
    /// Transparent always-on-top overlay (size etc. in Settings). Never takes focus from the game.
    /// Ctrl+Alt+L lock / unlock (locked = click-through), Ctrl+Alt+R reset, Ctrl+Alt+H hide / show (keys in Settings).
    /// </summary>
    public sealed class OverlayWindow : Window
    {
        const int HkLock = 1, HkReset = 2, HkHide = 3;
        const int VkMenu = 0x12;

        readonly Meter meter;
        readonly Status status;
        readonly MeterView view;
        readonly TextBlock title;
        readonly TextBlock lockButton;
        readonly DispatcherTimer timer;
        IntPtr hwnd = IntPtr.Zero;
        volatile bool locked;

        // Alt+click unlock. While locked the meter is click-through, so clicks land on the game (and the game's
        // anti-cheat keeps other programs from seeing those clicks). Instead a tiny "hotspot" window sits over
        // the padlock: click-through normally, clickable only while Alt is held, so the click lands on our window.
        // Alt is tracked with raw input: the game hides it from GetAsyncKeyState and keyboard hooks while focused.
        const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";
        const string GlyphLocked = "", GlyphUnlocked = "";
        bool rawInputOk = true;
        bool altDown;                                         // from raw input (UI thread only)
        UnlockHotspot hotspot;
        DateTime? hoverSince;
        bool hotspotReady;

        public OverlayWindow(Meter meter, Status status, Func<int, bool> isMe)
        {
            this.meter = meter;
            this.status = status;

            Title = "Aion2 DPS";
            Width = Settings.WindowWidth;
            Height = Settings.TitleBarHeight + MeterView.TotalHeight;
            var pos = SavedPosition.Load();
            Left = pos.X;
            Top = pos.Y;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            Opacity = 1 - Math.Clamp(Settings.TransparencyPercent, 0, 90) / 100.0;
            UseLayoutRounding = true;

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(Settings.TitleBarHeight) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var bar = new Border { Background = Theme.TitleBg };
            var dock = new DockPanel();
            bar.Child = dock;
            AddButton(dock, "x", () => Close());
            lockButton = AddButton(dock, GlyphUnlocked, ToggleLock);
            lockButton.FontFamily = new FontFamily(IconFont);
            lockButton.FontSize = Settings.PadlockFontSize;
            lockButton.ToolTip = "Lock (Alt+click to unlock)";
            AddButton(dock, "reset", meter.Reset);
            title = new TextBlock
            {
                Text = "AION2 DPS",
                Foreground = Theme.Dim,
                FontSize = Settings.TitleFontSize,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            dock.Children.Add(title);                        // last child fills the remaining width
            bar.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ButtonState != MouseButtonState.Pressed) return;
                DragMove();                                  // returns once the drag is finished
                SavedPosition.Save(Left, Top);
            };
            Grid.SetRow(bar, 0);
            grid.Children.Add(bar);

            view = new MeterView(isMe);
            Grid.SetRow(view, 1);
            grid.Children.Add(view);
            Content = grid;

            SourceInitialized += OnSourceInitialized;
            Closed += (s, e) =>
            {
                timer.Stop();
                SavedPosition.Save(Left, Top);
                if (hwnd != IntPtr.Zero)
                    for (int id = HkLock; id <= HkHide; id++) Native.UnregisterHotKey(hwnd, id);
                hotspot?.Close();
            };
            ContentRendered += (s, e) =>
            {
                if (hotspot != null) return;
                hotspot = new UnlockHotspot { Owner = this };          // owned = always stays above the meter
                hotspot.Clicked += () => { if (locked && hotspotReady) ToggleLock(); };
                UpdateHotspot();
            };


            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Settings.RefreshMs) };
            timer.Tick += (s, e) => Refresh();
            timer.Start();
        }

        static TextBlock AddButton(DockPanel dock, string text, Action action)
        {
            var b = new TextBlock
            {
                Text = text,
                Foreground = Theme.Dim,
                FontSize = Settings.ButtonFontSize,
                Margin = new Thickness(5, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand
            };
            b.MouseLeftButtonDown += (s, e) => { action(); e.Handled = true; };
            DockPanel.SetDock(b, Dock.Right);
            dock.Children.Add(b);
            return b;
        }

        void OnSourceInitialized(object sender, EventArgs e)
        {
            hwnd = new WindowInteropHelper(this).Handle;
            SetExStyle(false);
            var src = HwndSource.FromHwnd(hwnd);
            if (src != null) src.AddHook(WndProc);
            const uint modifiers = 0x0001 | 0x0002 | 0x4000;     // ALT | CTRL | NOREPEAT
            Native.RegisterHotKey(hwnd, HkLock, modifiers, char.ToUpperInvariant(Settings.HotkeyLock));    // letter key code = its capital letter
            Native.RegisterHotKey(hwnd, HkReset, modifiers, char.ToUpperInvariant(Settings.HotkeyReset));
            Native.RegisterHotKey(hwnd, HkHide, modifiers, char.ToUpperInvariant(Settings.HotkeyHide));

            // keyboard raw input, delivered to this window even while it's in the background (RIDEV_INPUTSINK)
            var dev = new[] { new Native.RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x06, Flags = 0x00000100, Target = hwnd } };
            rawInputOk = Native.RegisterRawInputDevices(dev, 1, (uint)Marshal.SizeOf<Native.RAWINPUTDEVICE>());
        }

        /// <summary>WM_INPUT: track Alt down / up. Only reads; the key still goes to the game as normal.</summary>
        void OnRawInput(IntPtr lParam)
        {
            uint headerSize = (uint)Marshal.SizeOf<Native.RAWINPUTHEADER>();
            uint size = 0;
            Native.GetRawInputData(lParam, 0x10000003, IntPtr.Zero, ref size, headerSize);   // RID_INPUT: ask the size
            if (size == 0 || size > 256) return;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (Native.GetRawInputData(lParam, 0x10000003, buf, ref size, headerSize) != size) return;
                var header = Marshal.PtrToStructure<Native.RAWINPUTHEADER>(buf);
                if (header.Type != 1) return;                                                 // RIM_TYPEKEYBOARD
                var kb = Marshal.PtrToStructure<Native.RAWKEYBOARD>(buf + (int)headerSize);
                if (kb.VKey != VkMenu && kb.VKey != 0xA4 && kb.VKey != 0xA5) return;          // Alt / LAlt / RAlt
                bool down = (kb.Flags & 0x01) == 0;                                           // RI_KEY_BREAK = released
                if (down == altDown) return;                                                  // ignore auto-repeat
                altDown = down;
                UpdateHotspot();                                                              // arm / disarm right away
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        /// <summary>Always: no-activate + tool window (no focus steal, no taskbar button). Optionally: click-through.</summary>
        void SetExStyle(bool clickThrough)
        {
            if (hwnd == IntPtr.Zero) return;
            int style = Native.GetWindowLong(hwnd, -20);
            style |= 0x08000000 | 0x00000080;                      // NOACTIVATE | TOOLWINDOW
            if (clickThrough) style |= 0x00000020;                  // TRANSPARENT
            else style &= ~0x00000020;
            Native.SetWindowLong(hwnd, -20, style);
        }

        void ToggleLock()
        {
            SetLocked(!locked);
            SavedSettings.Current.Locked = locked;                  // remembered for next start
            SavedSettings.Current.Save();
        }

        /// <summary>Put the window in the locked / unlocked state (state, click-through, icon, hotspot together).</summary>
        void SetLocked(bool value)
        {
            locked = value;
            SetExStyle(locked);                                     // locked = fully click-through
            lockButton.Text = locked ? GlyphLocked : GlyphUnlocked;
            lockButton.ToolTip = locked ? "Locked (Alt+click to unlock)" : "Lock (Alt+click to unlock)";
            UpdateHotspot();
        }

        bool AltHeld() => altDown || (Native.GetAsyncKeyState(VkMenu) & 0x8000) != 0 || GameCursorFreed();

        /// <summary>
        /// The game is in front and has let go of the cursor (visible, not clipped to the game window).
        /// While the game is focused it hides Alt from us, but this is what holding Alt does in-game.
        /// Note it is also true with a game menu open that frees the cursor.
        /// </summary>
        static bool GameCursorFreed()
        {
            var fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var cls = new System.Text.StringBuilder(64);
            Native.GetClassName(fg, cls, cls.Capacity);
            if (cls.ToString() != "UnrealWindow") return false;                // only for the game window

            var ci = new Native.CURSORINFO { Size = Marshal.SizeOf<Native.CURSORINFO>() };
            if (!Native.GetCursorInfo(ref ci) || (ci.Flags & 0x1) == 0) return false;   // CURSOR_SHOWING
            if (!Native.GetClipCursor(out var clip)) return false;
            int vx = Native.GetSystemMetrics(76), vy = Native.GetSystemMetrics(77);     // virtual screen (all monitors)
            int vw = Native.GetSystemMetrics(78), vh = Native.GetSystemMetrics(79);
            return clip.Left <= vx && clip.Top <= vy && clip.Right >= vx + vw && clip.Bottom >= vy + vh;   // not clipped
        }

        /// <summary>
        /// Shown only while locked, placed over the padlock. Clickable only once Alt is held AND the cursor has
        /// rested on the padlock for UnlockDwell, so a stray click can't unlock the meter.
        /// Padlock colour: dim = idle, white = Alt held, orange = hovering (wait), green = click to unlock.
        /// </summary>
        void UpdateHotspot()
        {
            if (hotspot == null) return;
            bool show = locked && IsVisible;
            bool alt = show && AltHeld();
            bool hovering = alt && hotspot.CursorOver();

            if (!hovering) hoverSince = null;
            else if (hoverSince == null) hoverSince = DateTime.UtcNow;
            bool ready = hovering && DateTime.UtcNow - hoverSince.Value >= Settings.UnlockDwell;

            lockButton.Foreground = ready ? Theme.UnlockReady : hovering ? Theme.UnlockWait : alt ? Theme.Fg : Theme.Dim;

            if (!show)
            {
                if (hotspot.IsVisible) hotspot.Hide();
                return;
            }
            var p = lockButton.TranslatePoint(new Point(-4, -3), this);   // a little padding around the glyph
            hotspot.Left = Left + p.X;
            hotspot.Top = Top + p.Y;
            hotspot.Width = lockButton.ActualWidth + 8;
            hotspot.Height = lockButton.ActualHeight + 6;
            if (!hotspot.IsVisible) hotspot.Show();
            hotspot.SetClickThrough(!ready);
            hotspotReady = ready;
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == 0x00FF)                                      // WM_INPUT (left unhandled so Windows cleans it up)
            {
                OnRawInput(lParam);
                return IntPtr.Zero;
            }

            if (msg == 0x0312)                                      // WM_HOTKEY
            {
                switch (wParam.ToInt32())
                {
                    case HkLock: ToggleLock(); break;
                    case HkReset: meter.Reset(); break;
                    case HkHide:
                        Visibility = Visibility == Visibility.Visible ? Visibility.Hidden : Visibility.Visible;
                        UpdateHotspot();
                        break;
                }
                handled = true;
            }
            return IntPtr.Zero;
        }

        void Refresh()
        {
            UpdateHotspot();                                        // also catches Alt via GetAsyncKeyState if raw input misses it

            var (rows, elapsed) = meter.Snapshot();
            int secs = (int)elapsed;
            title.Text = "AION2 DPS   " + (secs / 60) + ":" + (secs % 60).ToString("00") +
                         (rawInputOk ? "" : "   (alt+click off: Ctrl+Alt+" + Settings.HotkeyLock + ")");
            view.Set(rows, status.Text());
        }
    }
}
