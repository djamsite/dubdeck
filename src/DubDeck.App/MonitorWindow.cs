using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using DubDeck.Service;
using Drawing = System.Drawing;
using Imaging = System.Windows.Interop.Imaging;

namespace DubDeck.App;

/// <summary>
/// Contract the detached job windows use to talk back to the main window. Implemented by
/// <see cref="MainWindow"/>; handed to every <see cref="Bridge"/> so the web UI can pop a job out.
/// </summary>
public interface IDetachHost
{
    /// <summary>Starts DubDeck again with administrator rights and closes this one. False if the user said no.</summary>
    bool RestartAsAdmin();
    /// <summary>Pop a job into its own taskbar window (no-op if already detached).</summary>
    void Detach(string jobId);
    /// <summary>Called by a detached window when it closes, so the host forgets it.</summary>
    void OnDetachedClosed(string jobId);
    /// <summary>Open or close the side monitor; null switches it over.</summary>
    void Mini(bool? on);
    /// <summary>Whether the side monitor may appear by itself while the main window is away.</summary>
    void MiniAuto(bool enabled);
    /// <summary>The side monitor tells how tall its content is.</summary>
    void MiniHeight(double height);
    /// <summary>The last result was cleared: a side monitor that came by itself may go.</summary>
    void MiniDone();
    /// <summary>Put the side monitor back in its corner.</summary>
    void MiniHome();
    /// <summary>A job just ended: the side monitor hops, and stays open until someone looks.</summary>
    void MiniHop();
    /// <summary>Bring the main window back, with this job open if one is given.</summary>
    void ShowMain(string? jobId = null);
}

/// <summary>
/// A standalone, taskbar-visible window that watches a single copy job. It hosts its own WebView2
/// pointed at <c>mini.html?job={id}</c> (the side monitor page, for one job) and its own <see cref="Bridge"/>, so it shows
/// live progress and can pause/resume/stop. The copy engine is shared and completely untouched, this
/// window is only a viewer. Closing it does not touch the job.
/// </summary>
public sealed class MonitorWindow : Window
{
    private readonly WebView2 _web = new();
    private readonly JobManager _jobs;
    private readonly IDetachHost _host;
    private readonly string _jobId;
    private Bridge? _bridge;

    public string JobId => _jobId;

    public MonitorWindow(CoreWebView2Environment env, JobManager jobs, IDetachHost host, string jobId)
    {
        _jobs = jobs;
        _host = host;
        _jobId = jobId;

        Title = "DubDeck";
        Width = 330;
        Height = 520;
        MinWidth = 270;
        MinHeight = 190;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Background = System.Windows.Media.Brushes.Black;
        Content = _web;

        try
        {
            var path = Environment.ProcessPath;
            var ico = path != null ? Drawing.Icon.ExtractAssociatedIcon(path) : null;
            if (ico != null)
                Icon = Imaging.CreateBitmapSourceFromHIcon(ico.Handle,
                    System.Windows.Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        }
        catch { /* default icon */ }

        Loaded += async (_, _) => await InitAsync(env);
        Closed += (_, _) =>
        {
            try { _bridge?.Dispose(); } catch { }
            _host.OnDetachedClosed(_jobId);
        };
    }

    private async Task InitAsync(CoreWebView2Environment env)
    {
        try
        {
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;

            var uiFolder = Path.Combine(AppContext.BaseDirectory, "ui");
            core.SetVirtualHostNameToFolderMapping("app.dubdeck", uiFolder, CoreWebView2HostResourceAccessKind.Allow);

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.NewWindowRequested += (_, a) => { a.Handled = true; };

            // Keep the OS taskbar button + title live with the job's progress: the detached web view
            // sets document.title to "<pct>% · <name>", which WebView2 surfaces here.
            core.DocumentTitleChanged += (_, _) =>
            {
                try { Title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "DubDeck" : core.DocumentTitle; } catch { }
            };

            _bridge = new Bridge(core, _jobs, _host);
            core.Navigate($"https://app.dubdeck/console/mini.html?job={Uri.EscapeDataString(_jobId)}");
        }
        catch
        {
            Close(); // no blank window if the view can't start
        }
    }
}
