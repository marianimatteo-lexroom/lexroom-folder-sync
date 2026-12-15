using FolderSync.Core;

// foldersync-cli: runs the sync logic against folders on any OS (used for the Linux end-to-end test and debugging).
// The token is read from an environment variable, never from argv, and is never printed.

static int Usage()
{
    Console.Error.WriteLine("""
        usage: foldersync-cli --root PATH [--root PATH ...] --endpoint URL [options]
          --token-env VAR    env var holding the API token (default LEXROOM_API_TOKEN)
          --state PATH       SQLite state file (default <local app data>/foldersync-cli/state.sqlite; must be outside every --root)
          --poll SECONDS     full rescan interval in watch mode (default 300)
          --stability SEC    seconds a file must be unchanged before upload (default 5)
          --once             scan, upload until settled, print stats, exit (exit code 1 on errors or a blocked token)
        """);
    return 2;
}

var roots = new List<string>();
string endpoint = "", tokenEnv = "LEXROOM_API_TOKEN";
string? statePath = null;
double poll = SyncConfig.RescanInterval.TotalSeconds, stability = 5;
var once = false;

for (var i = 0; i < args.Length; i++)
{
    string Next() => ++i < args.Length ? args[i] : throw new ArgumentException("missing value for " + args[i - 1]);
    try
    {
        switch (args[i])
        {
            case "--root": roots.Add(Next()); break;
            case "--endpoint": endpoint = Next(); break;
            case "--token-env": tokenEnv = Next(); break;
            case "--state": statePath = Next(); break;
            case "--poll": poll = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
            case "--stability": stability = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
            case "--once": once = true; break;
            default: return Usage();
        }
    }
    catch (Exception e) when (e is ArgumentException or FormatException) { return Usage(); }
}
if (roots.Count == 0 || endpoint.Length == 0) return Usage();

var token = Environment.GetEnvironmentVariable(tokenEnv);
if (string.IsNullOrEmpty(token))
{
    Console.Error.WriteLine($"error: environment variable {tokenEnv} is not set");
    return 2;
}

var stateFile = Path.GetFullPath(statePath ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "foldersync-cli", "state.sqlite"));
foreach (var root in roots)
{
    if (PathUtil.IsSameOrInside(stateFile, root))
    {
        Console.Error.WriteLine($"error: --state {stateFile} is inside watched folder {root}; choose a path outside every --root");
        return 2;
    }
}

string Stamp() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
void Log(string message) => Console.WriteLine($"[{Stamp()}] {message}");
string Describe(SyncStats s) =>
    $"indexed={s.Indexed} pending={s.Pending} uploaded={s.Uploaded} errored={s.Errored}" + (s.GlobalError != null ? $" blocked=\"{s.GlobalError}\"" : "");

try
{
    using var store = new StateStore(stateFile);
    var fs = new RealFileSystem(Path.Combine(Path.GetDirectoryName(stateFile)!, "staging"));
    var uploader = new HttpUploader(() => endpoint, () => token, fs);
    var config = new SyncConfig
    {
        StabilityWindow = TimeSpan.FromSeconds(stability),
        Rescan = TimeSpan.FromSeconds(poll),
        Cooldown = new RetryPolicy(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(5)),
    };
    var engine = new SyncEngine(config, store, uploader, fs, new SystemClock(), Log);
    var watched = roots.Select(r => PathUtil.ToRoot(Path.GetFullPath(r))).ToList();
    engine.SetRoots(watched);

    if (once)
    {
        var stats = await engine.RunUntilSettledAsync(waitForRetries: true);
        Log("settled: " + Describe(stats));
        return stats.Errored == 0 && stats.GlobalError == null ? 0 : 1;
    }

    using var hub = new WatcherHub(engine);
    hub.SetRoots(watched);
    engine.Start();
    Log($"watching {watched.Count} folder(s), full rescan every {(int)poll}s. Ctrl-C to stop.");
    var last = "";
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    try
    {
        while (true)
        {
            await Task.Delay(1000, stop.Token);
            hub.Refresh();
            var line = Describe(engine.Stats());
            if (line != last) { Log(line); last = line; }
        }
    }
    catch (OperationCanceledException) { }
    await engine.StopAsync();
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine("error: " + e.Message);
    return 1;
}
