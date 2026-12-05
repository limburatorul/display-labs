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
///     SHA-256 are the published ones. Setup then asks for elevation itself, stops Display Labs and Spanwyse, and
///     starts the new version; a "no" to the UAC prompt leaves this version running as it was;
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
        return release.Version > Current ? release : null;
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

    /// <summary>Downloads the installer, reporting 0..1 progress, and returns its path. Throws IOException when what arrived is not what was published.</summary>
    public static async Task<string> Download(Release release, IProgress<double> progress)
    {
        string path = Path.Combine(Path.GetTempPath(), release.Name);
        using var cts = new CancellationTokenSource(FetchInstaller);
        using (var response = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(cts.Token);
            await using var file = File.Create(path);
            var buffer = new byte[128 * 1024];
            long done = 0;
            int n;
            while ((n = await source.ReadAsync(buffer, cts.Token)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, n), cts.Token);
                done += n;
                if (done > release.Size) break;   // more than was published: stop, Verify refuses it
                progress.Report((double)done / release.Size);
            }
        }
        Verify(path, release);
        return path;
    }

    /// <summary>This file is about to be run as an installer, so one that differs from what was published never is.</summary>
    public static void Verify(string path, Release release)
    {
        long length = new FileInfo(path).Length;
        string? problem =
            length != release.Size ? $"The download is {length:N0} bytes, expected {release.Size:N0}." :
            !Hash(path).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase) ? "The download doesn't match the checksum GitHub published for it." :
            null;
        if (problem is null) return;
        File.Delete(path);
        throw new IOException(problem);

        static string Hash(string file)
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }

    /// <summary>
    /// Starts the installer silently. Not Verb = "runas": Setup asks for elevation itself (PrivilegesRequired=admin) and so
    /// can start the new version again as the signed-in user. Throws Win32Exception when it could not be started.
    /// </summary>
    public static void Install(string installer) =>
        Process.Start(new ProcessStartInfo(installer, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART") { UseShellExecute = true });
}
