using System.Text.RegularExpressions;

namespace FolderSync.Core.Tests;

/// <summary>
/// The app never writes to a watched folder. Source files outside a short allowlist (which only touch the app's own data
/// folder) must not use mutating file APIs, so a new write path has to be added on purpose.
/// </summary>
public class ReadOnlyGuardTests
{
    private static readonly string[] Allowed = { "RealFileSystem.cs", "SettingsStore.cs", "StateStore.cs", "DpapiSecretStore.cs" };

    private static readonly Regex Mutating = new(
        @"File\.(Delete|Move|Copy|Replace|Create|Write\w*|Append\w*|SetAttributes|SetLastWrite\w*|SetCreation\w*|Open(?!Read))\b|" +
        @"Directory\.(Delete|Move|CreateDirectory|SetLastWrite\w*)\b|FileMode\.(Create|CreateNew|OpenOrCreate|Append|Truncate)\b|" +
        @"FileAccess\.(Write|ReadWrite)\b|\bnew\s+(StreamWriter|FileInfo\([^)]*\)\.Create)|\.(Delete|MoveTo|CopyTo|Create|CreateSubdirectory)\(\)|" +
        @"CreateSymbolicLink|CreateHardLink",
        RegexOptions.Compiled);

    private static string SourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "FolderSync.Core"))) return Path.Combine(dir.FullName, "src");
        throw new DirectoryNotFoundException("windows/src not found");
    }

    [Fact]
    public void OnlyTheAllowlistedFilesUseMutatingFileApis()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || Allowed.Contains(Path.GetFileName(file))) continue;
            foreach (var (line, n) in File.ReadLines(file).Select((l, i) => (l, i + 1)))
                if (!line.TrimStart().StartsWith("//") && Mutating.IsMatch(line)) offenders.Add($"{Path.GetFileName(file)}:{n}: {line.Trim()}");
        }
        Assert.True(offenders.Count == 0, "mutating file API outside the allowlist:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void TheGuardRecognisesMutatingCalls()
    {
        foreach (var bad in new[] { "File.Delete(p);", "File.WriteAllText(p, x);", "Directory.CreateDirectory(d);", "new FileStream(p, FileMode.Create)", "info.Delete()" })
            Assert.Matches(Mutating, bad);
        foreach (var good in new[] { "File.OpenRead(p)", "File.ReadAllText(p)", "new FileStream(p, FileMode.Open, FileAccess.Read)", "Directory.Exists(p)" })
            Assert.DoesNotMatch(Mutating, good);
    }

    [Fact]
    public void TheOnlyFileOpenedForWritingIsTheStagingFileInsideTheAppDataFolder()
    {
        using var rig = new Rig();
        using var stage = rig.Fs.CreateStagingFile();
        Assert.Single(Directory.GetFiles(rig.Data.Full("staging")));
        Assert.Empty(Directory.GetFiles(rig.Dir.Path));
    }
}
