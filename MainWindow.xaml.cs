using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace CleanMonitor;

public partial class MainWindow : Window
{
    private IntPtr _hwnd;
    private double _dpiF = 1.0;          // physical px per DIP
    private readonly Hardware _hw = new();
    private Thread _pollThread;
    private bool _light;
    private bool _permDismissed;
    private volatile bool _closing;

    private const string StorePath =
        @"%LOCALAPPDATA%\CleanMonitor\window.json";
    private const string PermStorePath =
        @"%LOCALAPPDATA%\CleanMonitor\perm.json";
    private const double NormalMaxWidth = 880;   // drag-resize width cap (matches XAML MaxWidth)
    private const double NormalDashMaxWidth = 820;  // dashboard width cap in normal (centered) state

    public MainWindow()
    {
        InitializeComponent();
        var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        footerVer.Text = ver is null ? "" : $"v{ver.Major}.{ver.Minor}" + (ver.Build >= 0 ? $".{ver.Build}" : "");
        Application.Current.Resources["BgGrad"] = BuildBgGrad();
        var rnd = new Random(7);
        var wb = new System.Windows.Media.Imaging.WriteableBitmap(96, 96, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null);
        var px = new byte[96 * 96 * 4];
        for (int i = 0; i < 96 * 96; i++)
        {
            px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = 128;
            px[i * 4 + 3] = (byte)rnd.Next(0, 17);
        }
        wb.WritePixels(new Int32Rect(0, 0, 96, 96), px, 96 * 4, 0);
        wb.Freeze();
        var ib = (System.Windows.Media.ImageBrush)Resources["Dither"];
        ib.ImageSource = wb;
        ib.RelativeTransform = null;
        ib.ViewportUnits = System.Windows.Media.BrushMappingMode.Absolute;
        ib.Viewport = new Rect(0, 0, 96, 96);
        ib.TileMode = System.Windows.Media.TileMode.Tile;
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyEdgeColor();
            var hs = HwndSource.FromHwnd(_hwnd);
            if (hs?.CompositionTarget?.TransformToDevice is Matrix m && m.M11 > 0.1)
                _dpiF = m.M11;
        };
        Loaded += OnLoaded;
        Closing += OnClosing;
        // MaxWidth caps drag-resize at 880. Restore it whenever the window leaves the
        // maximized state by ANY path (button, header double-click, or drag-restore),
        // so the cap is never left lifted.
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal) ApplyMaxLayout(false);
        };
        // The 880 width cap applies only while the window sits at its minimum height;
        // as soon as it is taller than that, the width resizes freely.
        SizeChanged += (_, _) =>
        {
            if (WindowState != WindowState.Maximized && ActualHeight > 0)
                MaxWidth = ActualHeight <= MinHeight + 0.5 ? NormalMaxWidth : double.PositiveInfinity;
        };
    }

    // ---------- geometry ----------

    private static string Store() =>
        Environment.ExpandEnvironmentVariables(StorePath);

    private static string PermStore() =>
        Environment.ExpandEnvironmentVariables(PermStorePath);

    // Remembered sensor-access grant: once the user clicks Grant, future launches
    // auto-elevate (App.OnStartup) and the permission modal never re-appears.
    internal static bool Granted()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(PermStore()));
            return doc.RootElement.GetProperty("granted").GetBoolean();
        }
        catch { return false; }
    }

    internal static void SetGranted(bool v)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(PermStore())!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(PermStore(), JsonSerializer.Serialize(new { granted = v }));
        }
        catch { }
    }

    private void OnLoaded(object s, RoutedEventArgs e)
    {
        RestoreGeometry();
        if (!IsElevated() && !_permDismissed)
            permOverlay.Visibility = Visibility.Visible;
        _pollThread = new Thread(PollLoop) { IsBackground = true };
        _pollThread.Start();
    }

    internal static bool IsElevated()
    {
        // IsInRole(Administrator) is unreliable: a filtered token still carries the
        // Administrators SID (deny-only), so it reports true even when not elevated.
        // The token integrity level is the real signal: High (>= 0x3000) = elevated.
        const int TokenIntegrityLevel = 25;
        const uint TOKEN_QUERY = 0x0008;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var h) || h == IntPtr.Zero)
            return false;
        try
        {
            GetTokenInformation(h, TokenIntegrityLevel, IntPtr.Zero, 0, out var len);
            if (len == 0) return false;
            var buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(len);
            try
            {
                if (!GetTokenInformation(h, TokenIntegrityLevel, buf, len, out _)) return false;
                var sidPtr = System.Runtime.InteropServices.Marshal.ReadIntPtr(buf); // TOKEN_MANDATORY_LABEL.Label.Sid
                if (sidPtr == IntPtr.Zero) return false;
                byte count = System.Runtime.InteropServices.Marshal.ReadByte(sidPtr, 1);
                if (count == 0 || count > 16) return false;   // guard against a corrupt/oversized SID
                uint level = (uint)System.Runtime.InteropServices.Marshal.ReadInt32(sidPtr, 8 + (count - 1) * 4);
                return level >= 0x3000; // High integrity or above
            }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
        }
        finally { CloseHandle(h); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);
    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, IntPtr TokenInformation, int TokenInformationLength, out int ReturnLength);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    // Live monitor scale: _dpiF is captured once at startup and goes stale when the
    // window moves between differently-scaled monitors (PerMonitorV2). Read the current
    // scale at save/restore/command time instead of the cached constant.
    private double DpiScale()
    {
        try { var d = VisualTreeHelper.GetDpi(this); if (d.DpiScaleX > 0.1) return d.DpiScaleX; } catch { }
        return _dpiF;
    }

    private void RestoreGeometry()
    {
        try
        {
            var txt = File.ReadAllText(Store());
            using var doc = JsonDocument.Parse(txt);
            var r = doc.RootElement;
            double x = r.GetProperty("x").GetDouble(), y = r.GetProperty("y").GetDouble();
            double w = r.GetProperty("w").GetDouble(), h = r.GetProperty("h").GetDouble();
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(w) || !double.IsFinite(h))
                throw new InvalidDataException("non-finite geometry");   // NaN/Inf would propagate through the clamps
            var wa = SystemParameters.WorkArea;
            double d = DpiScale();
            h = Math.Max(MinHeight, Math.Min(h / d, wa.Height));
            // Width cap applies only while the window sits at its minimum height
            // (same rule the SizeChanged handler enforces live).
            w = Math.Min(Math.Max(MinWidth, Math.Min(w / d, wa.Width)),
                         h <= MinHeight + 0.5 ? NormalMaxWidth : double.PositiveInfinity);
            x = Math.Max(wa.Left, Math.Min(x / d, wa.Right - w));
            y = Math.Max(wa.Top, Math.Min(y / d, wa.Bottom - h));
            Left = x; Top = y; Width = w; Height = h;
        }
        catch { /* first run: keep XAML defaults */ }
    }

    private void SaveGeometry()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(Store())!;
            Directory.CreateDirectory(dir);
            double d = DpiScale();
            File.WriteAllText(Store(), JsonSerializer.Serialize(new
            {
                x = Left * d, y = Top * d,
                w = Width * d, h = Height * d,
            }));
        }
        catch { }
    }

    private void OnClosing(object s, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        SaveGeometry();
        try { _pollThread?.Join(2000); } catch { }   // let the poll thread exit before disposing the hardware
        try { _hw.Dispose(); } catch { }
    }

    // ---------- native move / resize ----------

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 2;

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        ReleaseCapture();
        if (_hwnd == IntPtr.Zero) return;
        SendMessage(_hwnd, WM_NCLBUTTONDOWN, HTCAPTION, 0);
    }

    private void EdgeDown(object sender, MouseButtonEventArgs e)
    {
        int ht = (string)((FrameworkElement)sender).Tag switch
        {
            "l" => 10, "r" => 11, "t" => 12, "b" => 15,
            "lt" => 13, "rt" => 14, "lb" => 16, "rb" => 17,
            _ => HTCAPTION,
        };
        ReleaseCapture();
        if (_hwnd == IntPtr.Zero) return;
        SendMessage(_hwnd, WM_NCLBUTTONDOWN, ht, 0);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    // ---------- window buttons ----------

    private void MinClick(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaxClick(object s, RoutedEventArgs e) => ToggleMaximize();
    private void CloseClick(object s, RoutedEventArgs e) => Close();

    // MaxWidth caps drag-resize at 880. Lift it before maximizing so the window fills
    // the work area instead of being clamped to 880, and restore it on the way back.
    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            ApplyMaxLayout(false);
        }
        else
        {
            ApplyMaxLayout(true);
            WindowState = WindowState.Maximized;
        }
    }

    // When maximized the window fills the work area, so lift the width caps and let the
    // dashboard stretch to full width (gauges/tiles spread evenly across the screen).
    // Restore the normal centered 820 column on the way back.
    private void ApplyMaxLayout(bool maximized)
    {
        // Normal-state width cap follows the height rule: 880 only at minimum height,
        // free width above it (SizeChanged keeps this in step during live resizes).
        MaxWidth = maximized || ActualHeight > MinHeight + 0.5
            ? double.PositiveInfinity
            : NormalMaxWidth;
        DashGrid.HorizontalAlignment = maximized ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        DashGrid.MaxWidth = maximized ? double.PositiveInfinity : NormalDashMaxWidth;
        // Fully stretched: centre the capped cards in their cells and pull them
        // in a little so the air between neighbours grows instead of staying put.
        var gm = maximized ? 24.0 : 8.0;
        var tm = maximized ? 18.0 : 6.0;
        foreach (var c in GaugeRow.Children) if (c is Border b)
        {
            b.Margin = new Thickness(gm);
            b.HorizontalAlignment = maximized ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            b.MaxWidth = maximized ? 300 : double.PositiveInfinity;
        }
        foreach (var c in TileRow.Children) if (c is Border b)
        {
            b.Margin = new Thickness(tm);
            b.HorizontalAlignment = maximized ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            b.MaxWidth = maximized ? 235 : double.PositiveInfinity;
        }
        // Swap the maximize glyph for the restore (two-squares) glyph while maximized.
        MaxBtn.Content = maximized ? "\ue923" : "\ue922";
    }

    private void ThemeClick(object s, RoutedEventArgs e)
    {
        _light = !_light;
        var res = Application.Current.Resources;   // app-scoped brushes (App.xaml)
        var win = this.Resources;                   // window-scoped: BigValFg, CardShadow
        void Set(string k, string dark, string light) =>
            res[k] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_light ? light : dark));
        Set("Bg", "#0B0E14", "#F2F4F8");
        Set("Card", "#10141D", "#FFFFFF");
        Set("CardBorder", "#1C2434", "#D8DEE9");
        Set("Fg", "#E8ECF4", "#10141D");
        Set("Muted", "#8A93A6", "#5A6068");
        Set("Track", "#1A2130", "#E3E8F0");
        Set("BtnHover", "#22FFFFFF", "#22000000");
        // BigValFg lives in Window.Resources; writing it to Application.Resources would be
        // shadowed by the window copy and never reach the gauge bindings. CardShadow is
        // window-scoped too — reading it off Application.Resources returned null and threw
        // a NullReferenceException on .Opacity, so the theme toggle crashed every click.
        win["BigValFg"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_light ? "#3A3F47" : "#E8ECF4"));
        res["BgGrad"] = BuildBgGrad();
        ApplyGlow();
        ApplyEdgeColor();
        // CardShadow is a keyed resource used as a Style setter value, so WPF freezes it
        // on first application — mutating it in place threw "read-only state". The styles
        // now resolve it via DynamicResource, so swap in a fresh mutable effect instead.
        win["CardShadow"] = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Colors.Black,
            Opacity = _light ? 0.06 : 0.2,
            BlurRadius = _light ? 14 : 24,
            ShadowDepth = _light ? 3 : 4,
        };
    }

    // Fine-grained gradient: anchors subdivided every 0.05 so quantisation
    // steps are sub-perceptual (16-bit-like smoothness on an 8-bit surface).
    private LinearGradientBrush BuildBgGrad()
    {
        string[] hex = _light
            ? new[] { "#FFFFFF", "#F4F6FA", "#E8ECF3" }
            : new[] { "#1B2540", "#0D1119", "#0B0E14" };
        double[] at = { 0, 0.65, 1 };
        var c = hex.Select(h => (Color)ColorConverter.ConvertFromString(h)).ToArray();
        var stops = new GradientStopCollection();
        for (int seg = 0; seg < 2; seg++)
        {
            double t0 = at[seg], t1 = at[seg + 1];
            for (double t = t0; t < t1 - 1e-6; t += 0.02)
                stops.Add(new GradientStop(Lerp(c[seg], c[seg + 1], (t - t0) / (t1 - t0)), t));
        }
        stops.Add(new GradientStop(c[2], 1));
        return new LinearGradientBrush(stops, new Point(0, 0), new Point(0.7, 1));
    }
    private static Color Lerp(Color a, Color b, double f) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * f),
        (byte)(a.G + (b.G - a.G) * f),
        (byte)(a.B + (b.B - a.B) * f));

    // Color the DWM window border (top edge highlight) to match the app.
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
    private void ApplyEdgeColor()
    {
        if (_hwnd == IntPtr.Zero) return;
        Color c = (Color)ColorConverter.ConvertFromString(_light ? "#E8ECF3" : "#0B0E14");
        int argb = (c.A << 24) | (c.R << 16) | (c.G << 8) | c.B;
        if (DwmSetWindowAttribute(_hwnd, 34, ref argb, 4) != 0)
        {
            int dark = 1;
            DwmSetWindowAttribute(_hwnd, 20, ref dark, 4);
        }
    }

    // Light mode keeps the same hues but much softer halos.
    private void ApplyGlow()
    {
        foreach (var e in new[] { glowCpu, glowGpu, glowRam })
        {
            e.Opacity = _light ? 0.35 : 0.7;
            e.BlurRadius = _light ? 12 : 20;
        }
        foreach (var e in new[] { glowIcoPower, glowIcoClock, glowIcoGpuMem, glowIcoMem })
        {
            e.Opacity = _light ? 0.25 : 0.55;
            e.BlurRadius = _light ? 5 : 7;
        }
    }

    // ---------- metrics ----------

    private void PollLoop()
    {
        while (!_closing)
        {
            try
            {
                var s = _hw.Poll();
                if (_closing) break;
                Dispatcher.BeginInvoke(new Action(() => Apply(s)));
            }
            catch (Exception ex) { if (!_closing) Hardware.Log("poll: " + ex); }   // a transient failure must not kill polling; stay quiet while closing
            Thread.Sleep(1000);
        }
    }

    private void SetRing(System.Windows.Shapes.Path ring, double pct)
    {
        const double r = 70, cx = 75, cy = 75; // ring grid is 150x150, stroke 10
        pct = Math.Clamp(pct, 0, 100);
        if (pct <= 0.5) { ring.Data = null; return; }
        var fig = new StreamGeometry();
        using (var c = fig.Open())
        {
            c.BeginFigure(new Point(cx, cy - r), true, false);
            if (pct >= 99.5)
            {
                c.ArcTo(new Point(cx, cy + r), new Size(r, r), 0, true, SweepDirection.Clockwise, true, false);
                c.ArcTo(new Point(cx, cy - r), new Size(r, r), 0, true, SweepDirection.Clockwise, true, false);
            }
            else
            {
                double th = pct / 100.0 * 2 * Math.PI;
                var end = new Point(cx + r * Math.Sin(th), cy - r * Math.Cos(th));
                c.ArcTo(end, new Size(r, r), 0, pct > 50, SweepDirection.Clockwise, true, false);
            }
        }
        fig.Freeze();
        ring.Data = fig;
    }

    private static string GbLine(double mb, string suffix)
    {
        if (mb <= 0) return "";
        var v = mb / 1024;
        var s = v.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        if (s.EndsWith(".0")) s = s[..^2];
        return suffix.Length > 0 ? s + " GB " + suffix : s + " GB";
    }

    private void Apply(Snapshot s)
    {
        cpuName.Text = s.CpuName;
        gpuName.Text = s.GpuName;
        valCpu.Text = $"{s.CpuLoad:F0}%";
        subCpu.Text = s.CpuTemp > 0 ? $"{s.CpuTemp:F1} °C" : "";
        SetRing(ringCpu, s.CpuLoad);
        valGpu.Text = $"{s.GpuLoad:F0}%";
        subGpu.Text = s.GpuTemp > 0 ? $"{s.GpuTemp:F1} °C" : "";
        gpuTotal.Text = GbLine(s.GpuMemTotal, "VRAM");
        SetRing(ringGpu, s.GpuLoad);
        double ramPct = s.RamTotal > 0 ? s.RamUsed / s.RamTotal * 100 : 0;
        valRam.Text = $"{ramPct:F0}%";
        subRam.Text = s.RamTemp > 0 ? $"{s.RamTemp:F0} °C" : "";
        ramTotal.Text = GbLine(s.RamTotal, "");
        SetRing(ringRam, ramPct);
        tilePower.Text = s.CpuPower > 0 ? $"{s.CpuPower:F0} W" : "--";
        tileClock.Text = s.CpuClock > 0 ? $"{s.CpuClock / 1000:F2} GHz" : "--";
        tileGpuMem.Text = s.GpuMemUsed > 0 ? $"{s.GpuMemUsed / 1024:F1} GB" : "--";
        tileMem.Text = s.RamUsed > 0 ? $"{s.RamUsed / 1024:F1} GB" : "--";
    }

    private void PermGrant(object sender, MouseButtonEventArgs e)
    {
        permOverlay.Visibility = Visibility.Collapsed;
        if (IsElevated()) return;   // access already granted — sensors are live
        try
        {
            SetGranted(true);       // remember: future launches auto-elevate, no modal
            SaveGeometry();         // the elevated instance restores the current rect, not a stale one
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                System.Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Close();                // the elevated instance takes over
        }
        catch { permOverlay.Visibility = Visibility.Visible; }   // UAC denied: re-show so the user can retry
    }

    private void PermLater(object sender, MouseButtonEventArgs e)
    {
        _permDismissed = true;
        permOverlay.Visibility = Visibility.Collapsed;
    }
}