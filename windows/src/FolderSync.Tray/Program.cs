namespace FolderSync.Tray;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var singleInstance = new Mutex(true, @"Local\LexroomFolderSync", out var isFirst);
        if (!isFirst) return;
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
    }
}
