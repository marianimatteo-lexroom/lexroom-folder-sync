namespace FolderSync.Core;

public static class CredentialsSaver
{
    /// <summary>
    /// Saves the endpoint and/or token (blank means unchanged). If either value changed, the sync state is reset (decision B)
    /// even when a later step fails: an endpoint that was already saved must not leave the old state behind.
    /// Returns true when something changed. Exceptions of the failing step are rethrown after the reset.
    /// </summary>
    public static bool Save(SettingsStore settings, SyncEngine engine, string endpoint, string token)
    {
        var changed = false;
        try
        {
            if (endpoint.Trim().Length > 0) changed |= settings.SetEndpoint(endpoint);
            if (token.Trim().Length > 0) changed |= settings.SetToken(token);
        }
        finally
        {
            if (changed) engine.CredentialsChanged();
        }
        return changed;
    }
}
