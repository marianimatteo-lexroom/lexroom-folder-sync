using System.Diagnostics;
using FolderSync.Core;

namespace FolderSync.Tray;

/// <summary>The tray icon and its status menu. All sync logic lives in FolderSync.Core.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly SettingsStore settings;
    private readonly StateStore store;
    private readonly SyncEngine engine;
    private readonly WatcherHub watchers;
    private readonly NotifyIcon icon;
    private readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 1000 };
    private readonly ToolStripMenuItem stateItem = new("Starting...") { Enabled = false };
    private readonly ToolStripMenuItem countsItem = new("") { Enabled = false };
    private readonly ToolStripMenuItem lastSyncItem = new("") { Enabled = false };
    private readonly ToolStripMenuItem pauseItem = new("Pause");
    private int ticks;

    public TrayApp()
    {
        var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LexroomFolderSync");
        settings = new SettingsStore(dataDir, new DpapiSecretStore(Path.Combine(dataDir, "token.dat")));
        store = new StateStore(Path.Combine(dataDir, "state.sqlite"));
        var fs = new RealFileSystem(Path.Combine(dataDir, "staging"));
        var uploader = new HttpUploader(() => settings.Endpoint, () => settings.Token, fs);
        engine = new SyncEngine(new SyncConfig(), store, uploader, fs, new SystemClock(), m => Debug.WriteLine(m));
        watchers = new WatcherHub(engine);
        ApplyRoots();

        pauseItem.Click += (_, _) => { if (engine.Stats().Paused) engine.Resume(); else engine.Pause(); Refresh(); };
        var rescan = new ToolStripMenuItem("Rescan now");
        rescan.Click += async (_, _) =>
        {
            watchers.Refresh();
            await Task.Run(() => engine.RescanNowAsync());
            Refresh();
        };
        var folders = new ToolStripMenuItem("Choose folders...");
        folders.Click += (_, _) => { using var form = new FoldersForm(settings, engine, ApplyRoots); form.ShowDialog(); Refresh(); };
        var credentials = new ToolStripMenuItem("Set endpoint/token...");
        credentials.Click += (_, _) => { using var form = new CredentialsForm(settings, engine); form.ShowDialog(); Refresh(); };
        var quit = new ToolStripMenuItem("Quit");
        quit.Click += (_, _) => Quit();

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]
        {
            stateItem, countsItem, lastSyncItem, new ToolStripSeparator(),
            pauseItem, rescan, folders, credentials, new ToolStripSeparator(), quit,
        });
        icon = new NotifyIcon { ContextMenuStrip = menu, Icon = SystemIcons.Application, Text = "Lexroom Folder Sync", Visible = true };
        menu.Opening += (_, _) => Refresh();

        refreshTimer.Tick += (_, _) =>
        {
            Refresh();
            if (++ticks % 60 == 0) watchers.Refresh();
        };
        refreshTimer.Start();
        engine.Start();
        Refresh();
    }

    private void ApplyRoots()
    {
        var roots = settings.Roots;
        engine.SetRoots(roots);
        watchers.SetRoots(roots);
    }

    private void Refresh()
    {
        var s = engine.Stats();
        var state = StatusText.State(s);
        stateItem.Text = state;
        countsItem.Text = StatusText.Counts(s);
        lastSyncItem.Text = s.LastSync is { } t ? "Last sync: " + t.ToLocalTime().ToString("g") : "Last sync: never";
        lastSyncItem.Visible = true;
        pauseItem.Text = s.Paused ? "Resume" : "Pause";
        icon.Icon = s.GlobalError != null || s.Errored > 0 ? SystemIcons.Warning : SystemIcons.Application;
        var tip = "Lexroom Folder Sync: " + state;
        icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private void Quit()
    {
        refreshTimer.Stop();
        icon.Visible = false;
        watchers.Dispose();
        Task.Run(() => engine.StopAsync()).Wait(TimeSpan.FromSeconds(5));   // off the UI thread: the UI is blocked while waiting
        store.Dispose();
        ExitThread();
    }
}
