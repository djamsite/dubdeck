using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using DubDeck.Core;
using DubDeck.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using MessageBox = System.Windows.MessageBox;
using Application = System.Windows.Application;

namespace DubDeck.App;

public partial class MainWindow : Window, IDetachHost
{
    private readonly JobManager _jobs;
    private Bridge? _bridge;
    private Forms.NotifyIcon? _tray;
    private Drawing.Icon? _icon;
    private bool _reallyClosing;
    private CoreWebView2Environment? _env;
    private readonly Dictionary<string, MonitorWindow> _detached = new();

    public MainWindow()
    {
        InitializeComponent();
        // Start at about 65% x 78% of the monitor (1248 x 805 on full HD); the page sizes itself to the window.
        Width = Math.Clamp(SystemParameters.WorkArea.Width * 0.65, Math.Min(1100, SystemParameters.WorkArea.Width * 0.92), 1440);
        Height = Math.Clamp(SystemParameters.WorkArea.Height * 0.78, Math.Min(720, SystemParameters.WorkArea.Height * 0.92), 960);

        try { _jobs = new JobManager(new ConfigurationBuilder().Build(), NullLogger<JobManager>.Instance); }
        catch (Exception ex)
        {
            MessageBox.Show("DubDeck cannot open its job list:\n\n" + ex.Message, "DubDeck", MessageBoxButton.OK, MessageBoxImage.Error);
            Environment.Exit(1);
            throw; // never reached
        }
        _jobs.JobEnded += s => Tell(s, s.State switch
        {
            JobState.Completed => s.Message is null or "Done" ? $"Done. {s.Stats.FilesCopied:N0} file{(s.Stats.FilesCopied == 1 ? "" : "s")}, {Format.Bytes(s.Stats.BytesCopied)}." : s.Message,
            JobState.CompletedWithErrors => s.Message ?? "Done, with problems.",
            _ => "Failed. " + s.Message,
        }, s.State == JobState.Completed ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
        _jobs.JobNeedsYou += s => Tell(s, s.Message ?? "Needs you.", Forms.ToolTipIcon.Warning);
        // The job list is a file that every program of this user can change. With administrator rights, ask before it runs anything.
        if (Environment.IsPrivilegedProcess && _jobs.WouldStartByItself is { Count: > 0 } waiting)
            _jobs.StartsByItself = MessageBox.Show("DubDeck now runs as administrator. These jobs would start by themselves, now or at their time:\n\n"
                + string.Join("\n", waiting.Take(12).Select(x => x.Length > 160 ? x[..159] + "…" : x)) + (waiting.Count > 12 ? $"\nand {waiting.Count - 12} more" : "")
                + "\n\nLet them run with administrator rights? With No they wait until you start them.", "DubDeck", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        _ = _jobs.StartAsync(CancellationToken.None);

        TrySetIcon();
        SetUpTray();
        App.OnOpenedAgain(() => { if (_reallyClosing) return false; ShowFromTray(); return true; });
        Loaded += OnLoaded;
        // A Windows shutdown / sign-out is a real exit, not a minimise-to-tray: stop jobs gracefully.
        if (Application.Current != null) Application.Current.SessionEnding += (_, _) => _reallyClosing = true;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var dataDir = Path.Combine(_jobs.DataDir, "WebView2");
            Directory.CreateDirectory(dataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            _env = env; // shared with detached job windows
            await Web.EnsureCoreWebView2Async(env);
            var core = Web.CoreWebView2;

            var uiFolder = Path.Combine(AppContext.BaseDirectory, "ui");
            core.SetVirtualHostNameToFolderMapping("app.dubdeck", uiFolder, CoreWebView2HostResourceAccessKind.Allow);

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            // Open any real external link (docs etc.) in the system browser, never inside the app.
            core.NewWindowRequested += (_, a) => { a.Handled = true; TryOpenExternal(a.Uri); };

            // The pages come from the program folder, so cached copies only risk showing an old version after an update.
            try { await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache); } catch { }

            _bridge = new Bridge(core, _jobs, this);
            core.NavigationCompleted += (_, _) => Splash.Visibility = Visibility.Collapsed;
            core.Navigate("https://app.dubdeck/console/index.html" + Store.Query);
            _miniTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _miniTimer.Tick += (_, _) => CheckMini();
            _miniTimer.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "DubDeck needs the Microsoft Edge WebView2 runtime, which couldn't be started:\n\n" + ex.Message +
                "\n\nInstall the WebView2 runtime from Microsoft and reopen DubDeck.",
                "DubDeck", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void TrySetIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (path != null)
            {
                _icon = Drawing.Icon.ExtractAssociatedIcon(path);
                if (_icon != null)
                    Icon = Imaging.CreateBitmapSourceFromHIcon(_icon.Handle,
                        System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
        }
        catch { /* default icon */ }
    }

    private void SetUpTray()
    {
        _tray = new Forms.NotifyIcon
        {
            Text = "DubDeck",
            Visible = true,
            Icon = _icon ?? Drawing.SystemIcons.Application,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
        _tray.BalloonTipClicked += (_, _) => ShowFromTray();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open DubDeck", null, (_, _) => ShowFromTray());
        menu.Items.Add("Side monitor", null, (_, _) => Mini(null));
        menu.Items.Add("Exit", null, (_, _) => { _reallyClosing = true; Close(); });
        _tray.ContextMenuStrip = menu;
    }

    public bool RestartAsAdmin()
    {
        // The new one waits until this one is gone; both cannot use the job list at the same time.
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" }); }
        catch (System.ComponentModel.Win32Exception) { return false; }
        _reallyClosing = true;
        Dispatcher.BeginInvoke(Close);
        return true;
    }

    /// <summary>A Windows notification, unless DubDeck is what the user is looking at.</summary>
    private void Tell(JobSnapshot job, string text, Forms.ToolTipIcon icon) => Dispatcher.BeginInvoke(() =>
    {
        if (!_jobs.Settings.Notify || _reallyClosing || (IsActive && IsVisible)) return;
        _tray?.ShowBalloonTip(8000, job.Name.Length > 60 ? job.Name[..59] + "…" : job.Name, text.Length > 200 ? text[..199] + "…" : text, icon);
    });

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; // stay maximised if it was
        Activate();
        Topmost = true; Topmost = false;
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized) Hide(); // minimize to tray
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // First close hides to tray; "Exit" from the tray menu actually quits.
        if (!_reallyClosing)
        {
            e.Cancel = true;
            Hide();
            _tray?.ShowBalloonTip(1500, "DubDeck", "Still running in the tray. Right-click the icon to exit.", Forms.ToolTipIcon.Info);
            return;
        }
        base.OnClosing(e);
        Shutdown();
    }

    // ---- side monitor: by hand, or by itself while a job runs and this window is away ----

    private MiniWindow? _mini;
    private bool _miniAuto = true, _miniByHand, _miniClosed, _miniHold;
    private DateTime _idleSince = DateTime.MinValue;
    private System.Windows.Threading.DispatcherTimer? _miniTimer;

    private bool Away => !IsVisible || WindowState == WindowState.Minimized;

    public void Mini(bool? on)
    {
        var open = on ?? _mini == null;
        if (!open) { _miniClosed = true; _mini?.Close(); return; }
        _miniByHand = true;
        OpenMini();
    }

    public void MiniAuto(bool enabled) => _miniAuto = enabled;
    public void MiniHeight(double height) => _mini?.Fit(height);
    public void MiniHome() => _mini?.Home();
    public void MiniDone() { _miniHold = false; if (!_miniByHand && !_jobs.HasActiveJobs) _mini?.Close(); }
    public void MiniHop() { _miniHold = true; _mini?.Hop(); }
    public void ShowMain(string? jobId = null)
    {
        ShowFromTray();
        if (jobId == null) return;
        try { _ = Web.CoreWebView2?.ExecuteScriptAsync($"FC.openJob(FC.jobs.find((j) => j.id === {System.Text.Json.JsonSerializer.Serialize(jobId)}))"); } catch { /* closing */ }
    }

    private void OpenMini()
    {
        if (_mini != null || _env == null || _reallyClosing) return;
        _mini = new MiniWindow(_env, _jobs, this);
        _mini.Closed += (_, _) => { _mini = null; _miniByHand = _miniHold = false; };
        _mini.Show();
    }

    private void CheckMini()
    {
        var busy = _jobs.HasActiveJobs;
        if (busy) _idleSince = DateTime.UtcNow;
        if (!Away) { _miniClosed = _miniHold = false; if (_mini != null && !_miniByHand) _mini.Close(); return; }
        if (busy && _miniAuto && !_miniClosed) OpenMini();
        // A result stays until someone looks. Without one (stopped by hand) get out of the way after a moment.
        else if (_mini != null && !_miniByHand && !_miniHold && DateTime.UtcNow - _idleSince > TimeSpan.FromSeconds(12)) _mini.Close();
    }

    // ---- IDetachHost: pop a job into its own taskbar window ----

    public void Detach(string jobId)
    {
        if (string.IsNullOrEmpty(jobId) || _env == null) return;
        if (_detached.TryGetValue(jobId, out var existing)) { existing.Activate(); return; }
        if (_jobs.Get(jobId) == null) return; // unknown job
        var win = new MonitorWindow(_env, _jobs, this, jobId) { Owner = null };
        _detached[jobId] = win;
        win.Show();
        win.Activate();
    }

    public void OnDetachedClosed(string jobId)
    {
        _detached.Remove(jobId);
    }

    private void CloseAllDetached()
    {
        foreach (var win in _detached.Values.ToArray())
        {
            try { win.Close(); } catch { }
        }
        _detached.Clear();
    }

    private void Shutdown()
    {
        _miniTimer?.Stop();
        try { _mini?.Close(); } catch { }
        CloseAllDetached();
        try { _bridge?.Dispose(); } catch { }
        try { _jobs.StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(20)); } catch { }
        try { _jobs.Dispose(); } catch { }
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        _icon?.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private const string Home = "https://github.com/djamsite/dubdeck";

    private static void TryOpenExternal(string uri)
    {
        if (uri.TrimEnd('/') != Home) return; // the page can open this one address and nothing else
        try
        {
            // As administrator the browser must not get our rights: Explorer opens it with the rights of the user.
            if (Environment.IsPrivilegedProcess) System.Diagnostics.Process.Start(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), Home);
            else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Home) { UseShellExecute = true });
        }
        catch { }
    }
}
