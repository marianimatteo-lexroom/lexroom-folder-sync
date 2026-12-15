using FolderSync.Core;

namespace FolderSync.Tray;

/// <summary>Watched folders: local paths, mapped drives and UNC shares (\\server\share). Folders are never created or changed.</summary>
internal sealed class FoldersForm : Form
{
    private readonly SettingsStore settings;
    private readonly SyncEngine engine;
    private readonly Action applyRoots;
    private readonly ListBox list = new() { Left = 12, Top = 12, Width = 496, Height = 200, HorizontalScrollbar = true };

    public FoldersForm(SettingsStore settings, SyncEngine engine, Action applyRoots)
    {
        this.settings = settings;
        this.engine = engine;
        this.applyRoots = applyRoots;
        Text = "Watched folders";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(520, 260);

        var add = new Button { Text = "Add folder...", Left = 12, Top = 222, Width = 110 };
        var addNetwork = new Button { Text = "Add network path...", Left = 128, Top = 222, Width = 130 };
        var remove = new Button { Text = "Remove", Left = 264, Top = 222, Width = 80 };
        var close = new Button { Text = "Close", Left = 433, Top = 222, Width = 75, DialogResult = DialogResult.OK };
        Controls.AddRange(new Control[] { list, add, addNetwork, remove, close });
        AcceptButton = close;

        add.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Choose a folder to sync (read-only)", ShowNewFolderButton = false };
            if (dialog.ShowDialog(this) == DialogResult.OK) Add(dialog.SelectedPath);
        };
        addNetwork.Click += (_, _) =>
        {
            var path = Prompt.Ask(this, "Network folder", @"Path, for example \\server\share\Clienti");
            if (path != null) Add(path);
        };
        remove.Click += (_, _) =>
        {
            if (list.SelectedItem is not WatchedRoot root) return;
            engine.RemoveRoot(root.Id);   // stops the running batch and forgets the folder in the database only
            settings.RemoveFolder(root.Id);
            applyRoots();
            Reload();
        };
        Reload();
    }

    private void Add(string path)
    {
        var error = settings.AddFolder(path);
        if (error != null) { MessageBox.Show(this, error, "Lexroom Folder Sync", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        applyRoots();
        engine.ScanSoon();
        Reload();
    }

    private void Reload()
    {
        list.Items.Clear();
        foreach (var root in settings.Roots) list.Items.Add(root);
        list.DisplayMember = nameof(WatchedRoot.Path);
    }
}

internal static class Prompt
{
    public static string? Ask(IWin32Window owner, string title, string label)
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(440, 100),
        };
        var box = new TextBox { Left = 12, Top = 32, Width = 416 };
        var ok = new Button { Text = "OK", Left = 272, Top = 64, Width = 75, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Left = 353, Top = 64, Width = 75, DialogResult = DialogResult.Cancel };
        form.Controls.AddRange(new Control[] { new Label { Text = label, Left = 12, Top = 10, Width = 416 }, box, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
    }
}
