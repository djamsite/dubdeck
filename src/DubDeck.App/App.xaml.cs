using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace DubDeck.App;

public partial class App : Application
{
    // One copy per data folder: two would overwrite each other's jobs.json.
    private static Mutex? _only;
    private static EventWaitHandle? _show, _shown;

    protected override void OnStartup(StartupEventArgs e)
    {
        // As administrator, do not take orders for the browser part from the settings of the normal account.
        if (Environment.IsPrivilegedProcess)
            foreach (string k in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("WEBVIEW2_", StringComparison.OrdinalIgnoreCase)).ToList())
                Environment.SetEnvironmentVariable(k, null);
        // A file called portable.txt next to the program keeps jobs and settings there too, for use from a USB stick.
        if (Environment.GetEnvironmentVariable("DUBDECK_DATADIR") == null && File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt")))
            Environment.SetEnvironmentVariable("DUBDECK_DATADIR", Path.Combine(AppContext.BaseDirectory, "data"));
        else if (Environment.GetEnvironmentVariable("DUBDECK_DATADIR") == null && Store.DataDir is { } own)
            Environment.SetEnvironmentVariable("DUBDECK_DATADIR", own);
        DubDeck.Core.CopyJob.CanBeAdministrator = Store.Family == null;
        if (!ClaimOnlyCopy(Inbox.Leave(e.Args))) Environment.Exit(0); // before StartupUri can open a second window
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show("DubDeck hit an unexpected error:\n\n" + args.Exception.Message,
                "DubDeck", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
    }

    /// <summary>True if this is the only copy. Otherwise the open one is asked to show its window.</summary>
    private static bool ClaimOnlyCopy(string? note)
    {
        var dir = Inbox.DataDir;
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)).ToUpperInvariant();
        var id = @"Local\DubDeck-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];

        _only = new Mutex(false, id);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, id + "-show");
        _shown = new EventWaitHandle(false, EventResetMode.AutoReset, id + "-shown");
        if (Claim(0)) return true;

        AllowSetForegroundWindow(-1); // let the open copy come to the front
        _shown.Reset();
        _show.Set();
        // No answer means it is closing (up to 20 s while jobs stop). Take over once it is gone.
        for (var i = 0; i < 120; i++)
        {
            if (_shown.WaitOne(0) || (note != null && !File.Exists(note))) return false; // seen, or the note was picked up
            if (Claim(250)) { _show.Reset(); return true; }
        }
        return false;
    }

    private static bool Claim(int ms)
    {
        try { return _only!.WaitOne(ms); }
        catch (AbandonedMutexException) { return true; } // the last copy crashed; the lock is ours
    }

    /// <summary>Call <paramref name="show"/> on the UI thread whenever someone starts the app again.
    /// It returns false while the app is closing, so the new copy waits and takes over.</summary>
    internal static void OnOpenedAgain(Func<bool> show)
    {
        var ui = Current.Dispatcher;
        new Thread(() =>
        {
            while (_show!.WaitOne())
                try { if (ui.Invoke(show)) _shown!.Set(); } catch { return; }
        }) { IsBackground = true, Name = "opened-again" }.Start();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
