using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DisplayLabs;

/// <summary>
/// Updates from the public repository's latest GitHub release, the way Spanwyse did, installed the way Event Labs does:
///
///   • the release must carry DisplayLabs-v&lt;version&gt;-setup.exe, with the size and SHA-256 GitHub publishes for it;
///   • the installer is only downloaded from that repository's release downloads, and only run when its size and
///     SHA-256 are the published ones. Setup then asks for elevation itself, stops Display Labs, and
///     starts the new version; a "no" to the UAC prompt leaves this version running as it was;
///   • a copy installed by its setup downloads a newer version by itself into %TEMP%\ProtagonistLabs\DisplayLabs
///     (.part until size and SHA-256 are right), finds it there again after a restart, and checks it again right before
///     it runs;
///   • a check that fails (offline, GitHub busy or rate-limited, an odd answer) throws, so it is never mistaken for
///     "nothing newer".
/// </summary>
public static class Updater
{
    const string Repo = "limburatorul/display-labs";
    const string Api = $"https://api.github.com/repos/{Repo}/releases/latest";
    const string Downloads = $"https://github.com/{Repo}/releases/download/";

    public record Release(Version Version, string Notes, string Url, string Name, long Size, string Sha256);

    public static Version Current => typeof(Updater).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new Version(0, 0, 0);

    // No client-wide timeout: it would cover the body too and cut a slow installer download short. Each call brings its own.
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    static readonly TimeSpan ReadFeed = TimeSpan.FromSeconds(30), FetchInstaller = TimeSpan.FromMinutes(30);

    static Updater()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"DisplayLabs/{Current}");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    /// <summary>True for the exceptions a failed check or download throws (as opposed to a bug).</summary>
    public static bool Failed(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or IOException;

    /// <summary>The latest release when it is newer than what's running, else null. Throws when the check itself failed.</summary>
    public static async Task<Release?> Check()
    {
        using var cts = new CancellationTokenSource(ReadFeed);
        using var response = await Http.GetAsync(Api, cts.Token);
        response.EnsureSuccessStatusCode();   // 404, rate limit and 5xx are failures, not "nothing new"
        var release = Parse(await response.Content.ReadAsStringAsync(cts.Token));
        if (release.Version > Current) return release;
        // the setup that brought us here goes; with a download running, at the next check
        if (Directory.Exists(Folder) && Gate.Wait(0))
        {
            try
            {
                foreach (string old in Directory.GetFiles(Folder))
                    try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // in use: next time
            }
            finally { Gate.Release(); }
        }
        return null;
    }

    /// <summary>Reads GitHub's answer. Anything missing or odd is a JsonException: a release that can't be trusted is a failed check.</summary>
    public static Release Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) throw new JsonException($"tag \"{tag}\" is not a version");

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            string name = asset.GetProperty("name").GetString() ?? "";
            if (!Regex.IsMatch(name, @"^DisplayLabs-v[0-9.]+-setup\.exe$")) continue;
            string url = asset.GetProperty("browser_download_url").GetString() ?? "";
            // The installer comes from this repository's own downloads and nowhere else.
            if (url != $"{Downloads}{Uri.EscapeDataString(tag)}/{name}") throw new JsonException($"\"{url}\" is not this repository's download");
            string digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
            if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 || !digest[7..].All(Uri.IsHexDigit))
                throw new JsonException("the release has no SHA-256 for the installer");   // nothing to check it against: it doesn't get to run
            long size = asset.GetProperty("size").GetInt64();
            if (size <= 0) throw new JsonException("the release has no size for the installer");
            string notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            return new Release(new Version(version.Major, version.Minor, Math.Max(0, version.Build)), notes, url, name, size, digest[7..]);
        }
        throw new JsonException("the release has no installer");
    }

    /// <summary>Where the setup waits: temp, not the data folder, which Backup Labs backs up. The checks use their own.</summary>
    internal static string Folder = Path.Combine(Path.GetTempPath(), "ProtagonistLabs", "DisplayLabs");

    /// <summary>A copy installed by its setup. A build run from source downloads nothing by itself.</summary>
    internal static bool Installed = File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    /// <summary>Starts Setup and waits for it to end: a Setup that goes well stops this copy before then.</summary>
    internal static Func<string, Task> Launch = async installer =>
    {
        using var setup = Process.Start(new ProcessStartInfo(installer, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART") { UseShellExecute = true });
        if (setup is not null) await setup.WaitForExitAsync();
    };

    static readonly SemaphoreSlim Gate = new(1, 1);   // one download at a time
    static IProgress<double>? watching;               // who is shown the running download's progress
    static Version? dismissed;                        // this session only

    /// <summary>The release downloaded, verified and not yet installed: offered until it is.</summary>
    public static Release? Waiting { get; private set; }

    /// <summary>"Later": no bar and no notice for this version until Display Labs starts again. The menu keeps offering it.</summary>
    public static void Dismiss(Release release) => dismissed = release.Version;
    public static bool Dismissed(Release release) => dismissed == release.Version;

    /// <summary>Has the release's installer on the disk and checked, downloading it only if it isn't there already.</summary>
    public static async Task Prepare(Release release, IProgress<double>? progress = null)
    {
        (await Ready(release, progress)).Dispose();
        Waiting = release;
    }

    /// <summary>
    /// The installer, on the disk and just checked: the one downloaded earlier when it is still right, downloaded again
    /// otherwise. It comes back open for reading, so nothing can write to it between the check and the moment it runs.
    /// Throws when the download failed or isn't what was published.
    /// </summary>
    internal static async Task<FileStream> Ready(Release release, IProgress<double>? progress = null)
    {
        if (progress is not null) watching = progress;
        await Gate.WaitAsync();
        try
        {
            if (progress is not null) watching = progress;
            string path = Path.Combine(Folder, release.Name);
            if (Directory.Exists(Folder))
                foreach (string old in Directory.GetFiles(Folder).Where(f => !f.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // in use: next time
            if (await Open(path, release) is { } waiting) return waiting;
            if (Waiting?.Version == release.Version) Waiting = null;
            await Fetch(release, path + ".part");
            File.Move(path + ".part", path, overwrite: true);
            return await Open(path, release) ?? throw new IOException("The download doesn't match the checksum GitHub published for it.");
        }
        finally
        {
            watching = null;
            Gate.Release();
        }
    }

    static async Task Fetch(Release release, string part)
    {
        Directory.CreateDirectory(Folder);
        using var cts = new CancellationTokenSource(FetchInstaller);
        using var response = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cts.Token);
        await using var file = File.Create(part);
        var buffer = new byte[128 * 1024];
        long done = 0;
        int n;
        while ((n = await source.ReadAsync(buffer, cts.Token)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, n), cts.Token);
            done += n;
            if (done > release.Size) break;   // more than was published: stop, the check refuses it
            watching?.Report((double)done / release.Size);
        }
    }

    /// <summary>The file, open, when its size and SHA-256 are the published ones; anything else is deleted, never run.</summary>
    static async Task<FileStream?> Open(string path, Release release)
    {
        if (!File.Exists(path)) return null;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length == release.Size && Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            return stream;
        stream.Dispose();
        File.Delete(path);
        return null;
    }

    /// <summary>
    /// Checks the installer once more (it may have waited for days where other programs can write) and starts it silently,
    /// holding it open until it has started. Not Verb = "runas": Setup asks for elevation itself (PrivilegesRequired=admin)
    /// and so can start the new version again as the signed-in user. Throws Win32Exception when it could not be started.
    /// Coming back means Setup ended and this copy is still here: not installed (a "no" to the UAC prompt).
    /// </summary>
    public static async Task Install(Release release, IProgress<double>? progress = null)
    {
        using var setup = await Ready(release, progress);
        await Launch(setup.Name);
    }

    /// <summary>The checks: as if the app had just started again.</summary>
    internal static void Restart()
    {
        Waiting = null;
        dismissed = null;
    }
}
