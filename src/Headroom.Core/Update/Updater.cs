using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Headroom.Core.Update;

public sealed record ReleaseAsset(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("browser_download_url")] string Url,
    [property: JsonPropertyName("size")] long Size);

public sealed record GitHubRelease(
    [property: JsonPropertyName("tag_name")] string Tag,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("body")] string? Body,
    [property: JsonPropertyName("html_url")] string HtmlUrl,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("published_at")] DateTime? PublishedAt,
    [property: JsonPropertyName("assets")] IReadOnlyList<ReleaseAsset> Assets);

/// <summary>A newer release that has a downloadable exe and a checksum to verify it against.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string Notes, string PageUrl, ReleaseAsset Exe, ReleaseAsset Checksum, DateTime? Published);

public enum UpdateCheckOutcome { UpToDate, Available, NoUsableAsset, Failed }

public sealed record UpdateCheck(UpdateCheckOutcome Outcome, string Message, UpdateInfo? Update = null);

/// <summary>
/// In-app updater backed by GitHub Releases. The flow:
///  1. read the latest release from the public API (no token);
///  2. if its tag is newer than this build and it has <c>Headroom.exe</c> + <c>Headroom.exe.sha256</c>, offer it;
///  3. download to a temp file and verify SHA-256 — a mismatch is never installed;
///  4. swap: rename the running exe to <c>.old</c> (Windows allows renaming a running image), move the new one in, restart.
/// The old file is deleted on the next start. Nothing is installed without the user pressing the button.
/// </summary>
public sealed class Updater(string repo, Version current, HttpClient? http = null)
{
    public const string DefaultRepo = "techvibedz/headroom";
    public const string ExeAssetName = "Headroom.exe";
    public const string ChecksumAssetName = "Headroom.exe.sha256";

    private readonly HttpClient _http = http ?? CreateClient();

    public string Repo => repo;
    public Version Current => current;
    public string ReleasesPage => $"https://github.com/{repo}/releases";

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        // GitHub requires a User-Agent. Generic on purpose: nothing about the user or machine.
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Headroom-Updater", "1"));
        h.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return h;
    }

    public async Task<UpdateCheck> CheckAsync(CancellationToken ct = default)
    {
        GitHubRelease? release;
        try
        {
            using var resp = await _http.GetAsync($"https://api.github.com/repos/{repo}/releases/latest", ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new(UpdateCheckOutcome.UpToDate, "No releases published yet.");
            if (!resp.IsSuccessStatusCode)
                return new(UpdateCheckOutcome.Failed, $"GitHub answered {(int)resp.StatusCode} {resp.ReasonPhrase}.");
            release = await JsonSerializer.DeserializeAsync<GitHubRelease>(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(UpdateCheckOutcome.Failed, "GitHub didn't answer in time. Check your connection.");
        }
        catch (HttpRequestException e)
        {
            return new(UpdateCheckOutcome.Failed, "Couldn't reach GitHub: " + e.Message);
        }
        catch (JsonException)
        {
            return new(UpdateCheckOutcome.Failed, "GitHub sent a response Headroom couldn't read.");
        }
        return Evaluate(release, current);
    }

    /// <summary>Pure decision: is this release an installable update for <paramref name="current"/>?</summary>
    public static UpdateCheck Evaluate(GitHubRelease? release, Version current)
    {
        if (release is null || release.Draft || release.Prerelease)
            return new(UpdateCheckOutcome.UpToDate, "You're on the latest version.");
        if (ParseVersion(release.Tag) is not { } v)
            return new(UpdateCheckOutcome.Failed, $"The latest release tag \"{release.Tag}\" isn't a version number.");
        if (Normalize(v) <= Normalize(current))
            return new(UpdateCheckOutcome.UpToDate, $"You're on the latest version ({Display(current)}).");

        var exe = release.Assets.FirstOrDefault(a => a.Name.Equals(ExeAssetName, StringComparison.OrdinalIgnoreCase));
        var sum = release.Assets.FirstOrDefault(a => a.Name.Equals(ChecksumAssetName, StringComparison.OrdinalIgnoreCase));
        if (exe is null || sum is null)
            return new(UpdateCheckOutcome.NoUsableAsset, $"Version {Display(v)} is out, but its files aren't uploaded yet. Try again in a few minutes.");

        var info = new UpdateInfo(v, release.Tag, (release.Body ?? "").Trim(), release.HtmlUrl, exe, sum, release.PublishedAt);
        return new(UpdateCheckOutcome.Available, $"Version {Display(v)} is available.", info);
    }

    /// <summary>Release notes are Markdown; show them as plain text (bold/code/link markup removed, bullets kept).</summary>
    public static string PlainText(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n').Select(l =>
        {
            var t = l.TrimEnd();
            t = System.Text.RegularExpressions.Regex.Replace(t, @"^\s{0,3}#{1,6}\s+", "");
            t = System.Text.RegularExpressions.Regex.Replace(t, @"^(\s*)[-*]\s+", "$1• ");
            t = System.Text.RegularExpressions.Regex.Replace(t, @"\[([^\]]+)\]\([^)]+\)", "$1");
            return t.Replace("**", "").Replace("__", "").Replace("`", "");
        });
        return string.Join("\n", lines).Trim();
    }

    /// <summary>"v1.2.3", "1.2", "V2.0.0-beta" → Version; null if not a version.</summary>
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var s = tag.Trim().TrimStart('v', 'V');
        var cut = s.IndexOfAny(['-', '+', ' ']);
        if (cut >= 0) s = s[..cut];
        if (!s.Contains('.')) s += ".0";
        return Version.TryParse(s, out var v) ? v : null;
    }

    /// <summary>Treat missing components as 0 so 1.0 == 1.0.0 == 1.0.0.0.</summary>
    public static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    public static string Display(Version v) => v.Build > 0 || v.Revision <= 0 ? $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}" : v.ToString();

    /// <summary>Reads the hex digest from a checksum file ("&lt;hex&gt;" or "&lt;hex&gt;  Headroom.exe").</summary>
    public static string? ParseChecksum(string text)
    {
        var token = text.Trim().Split([' ', '\t', '\r', '\n', '*'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return token is { Length: 64 } && token.All(Uri.IsHexDigit) ? token.ToLowerInvariant() : null;
    }

    public static string Sha256Of(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>Downloads and verifies the update. Returns the path of the verified exe.</summary>
    public async Task<string> DownloadAsync(UpdateInfo u, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var expected = ParseChecksum(await _http.GetStringAsync(u.Checksum.Url, ct))
                       ?? throw new InvalidOperationException("The release's checksum file is malformed, so the update was not downloaded.");

        var dir = Path.Combine(Path.GetTempPath(), "Headroom-update");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, $"Headroom-{Display(u.Version)}.exe");
        var partial = target + ".part";

        using (var resp = await _http.GetAsync(u.Exe.Url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? u.Exe.Size;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(partial);
            var buf = new byte[1 << 16];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (total > 0) progress?.Report(Math.Min(1.0, done / (double)total));
            }
        }

        var actual = Sha256Of(partial);
        if (actual != expected)
        {
            File.Delete(partial);
            throw new InvalidOperationException("The download didn't match the published checksum, so it was discarded. Nothing was changed.");
        }
        File.Move(partial, target, overwrite: true);
        return target;
    }

    /// <summary>
    /// Replaces <paramref name="currentExe"/> with <paramref name="newExe"/>. Safe if it fails part-way:
    /// the running exe is only renamed, and it is put back if the new file can't be moved in.
    /// </summary>
    public static void Swap(string currentExe, string newExe)
    {
        var old = currentExe + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(currentExe, old);
        try
        {
            File.Move(newExe, currentExe);
        }
        catch
        {
            File.Move(old, currentExe);
            throw;
        }
    }

    /// <summary>Deletes the previous version left behind by <see cref="Swap"/>. Call at startup; it may still be locked for a moment.</summary>
    public static void CleanupOld(string currentExe)
    {
        var old = currentExe + ".old";
        for (var i = 0; i < 10 && File.Exists(old); i++)
        {
            try { File.Delete(old); }
            catch (IOException) { Thread.Sleep(300); }
            catch (UnauthorizedAccessException) { Thread.Sleep(300); }
        }
    }

    /// <summary>Starts the new exe and returns; the caller shuts down. A child of an elevated process stays elevated, so no second UAC prompt.</summary>
    /// <remarks>The new process waits for this one (by PID) to exit before starting its own sensors and ETW session.</remarks>
    public static void Restart(string exe) =>
        Process.Start(new ProcessStartInfo(exe, $"--updated {Environment.ProcessId}") { UseShellExecute = false });

    /// <summary>Startup side of <see cref="Restart"/>: wait (bounded) for the previous instance to finish shutting down.</summary>
    public static void WaitForPrevious(string[] args, TimeSpan timeout)
    {
        var i = Array.FindIndex(args, a => a.Equals("--updated", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out var pid)) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            p.WaitForExit(timeout);
        }
        catch (ArgumentException) { /* already gone */ }
        catch (InvalidOperationException) { }
    }
}
