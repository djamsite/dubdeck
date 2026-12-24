using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using DubDeck.Service;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Screen = System.Windows.Forms.Screen;

namespace DubDeck.App;

/// <summary>
/// The side monitor: a small window that stays on top of other apps and shows a rolling tape for each
/// running job. It sits in the bottom right corner, just above the clock, until it is dragged somewhere
/// else; that place is kept, also after a restart. Only a viewer with its own <see cref="Bridge"/>, like
/// <see cref="MonitorWindow"/>. It never takes the keyboard focus when it appears.
/// All placing is done in screen pixels, because the screens may each have their own scale.
/// </summary>
public sealed class MiniWindow : Window
{
    /// <summary>Where it was dragged to. Low on the screen it holds its bottom edge, so it grows upwards.</summary>
    private sealed record Spot(int X, int Y, bool Bottom);

    private const double Wide = 250;
    private readonly WebView2 _web = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x17, 0x19, 0x1d) };
    private readonly string _file;
    private readonly DispatcherTimer _dropped = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private Bridge? _bridge;
    private IntPtr _handle;
    private Spot? _spot; // null: in the corner
    private double _tall = 230;
    private bool _placing = true;
    private DispatcherTimer? _hop;
    private (int X, int Y, bool Down) _rest; // where it stands, and whether a hop must go down: it is at the top edge

    public MiniWindow(CoreWebView2Environment env, JobManager jobs, IDetachHost host)
    {
        _file = Path.Combine(jobs.DataDir, "side-monitor.json");
        try { if (File.Exists(_file)) _spot = JsonSerializer.Deserialize<Spot>(File.ReadAllText(_file)); } catch { /* use the corner */ }

        Title = "DubDeck side monitor";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Width = Wide;
        Height = _tall;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = System.Windows.Media.Brushes.Black;
        Content = _web;

        SourceInitialized += (_, _) => { _handle = new WindowInteropHelper(this).Handle; Place(); };
        Loaded += async (_, _) =>
        {
            try
            {
                await _web.EnsureCoreWebView2Async(env);
                var core = _web.CoreWebView2;
                core.SetVirtualHostNameToFolderMapping("app.dubdeck", Path.Combine(AppContext.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.Allow);
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsNonClientRegionSupportEnabled = true; // the page's top bar drags the window
                core.NewWindowRequested += (_, a) => a.Handled = true;
                core.NavigationCompleted += (_, _) => Tell();
                _bridge = new Bridge(core, jobs, host);
                core.Navigate("https://app.dubdeck/console/mini.html");
            }
            catch { Close(); }
        };
        LocationChanged += (_, _) => { if (!_placing) { _dropped.Stop(); _dropped.Start(); } };
        _dropped.Tick += (_, _) => Dropped();
        SystemParameters.StaticPropertyChanged += ScreenChanged;
        Closed += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= ScreenChanged;
            _hop?.Stop();
            if (_dropped.IsEnabled) Dropped();
            try { _bridge?.Dispose(); _web.Dispose(); } catch { }
        };
    }

    /// <summary>Grow or shrink to the content.</summary>
    public void Fit(double height)
    {
        _tall = height;
        if (_dropped.IsEnabled) return; // on the move: it is placed again once it is dropped
        Place();
    }

    /// <summary>Three small jumps that die out, to catch the eye. It ends exactly where it began.</summary>
    public void Hop()
    {
        if (!SystemParameters.ClientAreaAnimation) return; // animations are switched off in Windows
        _hop?.Stop();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var timer = _hop = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += (_, _) =>
        {
            var t = clock.Elapsed.TotalSeconds / 1.5;
            var held = _dropped.IsEnabled || (GetAsyncKeyState(1) & 0x8000) != 0; // someone may be dragging it
            if (t >= 1 || held || !IsLoaded) { timer.Stop(); if (!held && IsLoaded) Place(); return; }
            var lift = (int)Math.Round(Math.Abs(Math.Sin(t * 3 * Math.PI)) * (1 - t) * 34 * GetDpiForWindow(_handle) / 96);
            _placing = true;
            SetWindowPos(_handle, IntPtr.Zero, _rest.X, _rest.Y + (_rest.Down ? lift : -lift), 0, 0, NoSize | Quiet);
            _placing = false;
        };
        timer.Start();
    }

    /// <summary>Back to the corner above the clock.</summary>
    public void Home()
    {
        _dropped.Stop();
        _spot = null;
        Save();
        Place();
        Tell();
    }

    // The taskbar moved or changed size, or a screen came or went.
    private void ScreenChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.WorkArea)) Dispatcher.BeginInvoke(Place);
    }

    private void Place()
    {
        if (_handle == IntPtr.Zero) return;
        var main = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        // A place on a screen that is gone counts as the corner; it is kept for when the screen is back.
        var at = _spot is { } s ? Screen.AllScreens.FirstOrDefault(x => x.Bounds.Contains(s.X + 20, s.Bottom ? s.Y - 20 : s.Y + 20)) : null;
        var area = (at ?? main).WorkingArea;
        _placing = true;
        try
        {
            SetWindowPos(_handle, IntPtr.Zero, area.Left, area.Top, 0, 0, NoSize | Quiet); // take on the scale of that screen first
            var scale = GetDpiForWindow(_handle) / 96.0;
            int w = (int)Math.Round(Wide * scale), h = (int)Math.Round(Math.Clamp(_tall * scale, 80 * scale, area.Height * 0.8));
            int x = area.Right - w, y = area.Bottom - h;
            if (at != null)
            {
                x = Math.Clamp(_spot!.X, area.Left, Math.Max(area.Left, area.Right - w));
                y = Math.Clamp(_spot.Bottom ? _spot.Y - h : _spot.Y, area.Top, Math.Max(area.Top, area.Bottom - h));
            }
            _rest = (x, y, y - 40 * scale < area.Top);
            SetWindowPos(_handle, IntPtr.Zero, x, y, w, h, Quiet);
        }
        finally { _placing = false; }
    }

    private void Dropped()
    {
        if ((GetAsyncKeyState(1) & 0x8000) != 0 && IsLoaded) return; // still held: look again in a moment
        _dropped.Stop();
        if (!GetWindowRect(_handle, out var r)) return;
        var area = Screen.FromRectangle(System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)).WorkingArea;
        var low = r.Top + r.Bottom > area.Top + area.Bottom;
        var corner = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        var near = Math.Abs(r.Right - corner.Right) < 24 && Math.Abs(r.Bottom - corner.Bottom) < 24; // dropped at the corner: it clicks in
        _spot = near ? null : new Spot(r.Left, low ? r.Bottom : r.Top, low);
        Save();
        Place();
        Tell();
    }

    private void Save()
    {
        try { if (_spot == null) File.Delete(_file); else File.WriteAllText(_file, JsonSerializer.Serialize(_spot)); } catch { /* only the place is lost */ }
    }

    // The page shows its Back to the corner button only when there is somewhere to go back from.
    private void Tell()
    {
        try { _ = _web.CoreWebView2?.ExecuteScriptAsync($"document.documentElement.toggleAttribute('data-moved',{(_spot != null ? "true" : "false")})"); } catch { /* closing */ }
    }

    private const uint NoSize = 0x1, Quiet = 0x4 | 0x10; // keep the order of windows, and do not take the focus

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int t, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
}
