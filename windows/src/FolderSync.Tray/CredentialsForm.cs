using FolderSync.Core;

namespace FolderSync.Tray;

/// <summary>Endpoint URL and API token. A blank token field keeps the saved token; the token is never shown.</summary>
internal sealed class CredentialsForm : Form
{
    public CredentialsForm(SettingsStore settings, SyncEngine engine)
    {
        Text = "Lexroom endpoint and token";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(440, 170);

        var endpoint = new TextBox { Left = 12, Top = 30, Width = 416, Text = settings.Endpoint ?? "" };
        var token = new TextBox { Left = 12, Top = 82, Width = 416, UseSystemPasswordChar = true, PlaceholderText = settings.Token == null ? "" : "(saved, leave blank to keep)" };
        var save = new Button { Text = "Save", Left = 272, Top = 125, Width = 75, DialogResult = DialogResult.None };
        var cancel = new Button { Text = "Cancel", Left = 353, Top = 125, Width = 75, DialogResult = DialogResult.Cancel };
        Controls.AddRange(new Control[]
        {
            new Label { Text = "Endpoint URL (https://..., http only for localhost)", Left = 12, Top = 10, Width = 416 }, endpoint,
            new Label { Text = "API token", Left = 12, Top = 62, Width = 416 }, token, save, cancel,
        });
        AcceptButton = save;
        CancelButton = cancel;

        save.Click += (_, _) =>
        {
            try
            {
                var changed = false;
                if (endpoint.Text.Trim().Length > 0) changed |= settings.SetEndpoint(endpoint.Text);
                if (token.Text.Trim().Length > 0) changed |= settings.SetToken(token.Text);
                // A different server or token means everything is sent again, and a token block is lifted.
                if (changed) engine.CredentialsChanged();
                Close();
            }
            catch (Exception e) when (e is UploadException or ArgumentException or IOException)
            {
                MessageBox.Show(this, e.Message, "Lexroom Folder Sync", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
    }
}
