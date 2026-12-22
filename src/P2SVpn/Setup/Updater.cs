using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace P2SVpn.Setup;

internal sealed record UpdateInfo(Version Version, string Tag, string ExeUrl, string ShaUrl, string NotesUrl);

/// <summary>
/// Self-update from GitHub releases. The release workflow publishes P2SVpn.exe and
/// P2SVpn.exe.sha256 on every v* tag. An update downloads the new exe to the user's
/// profile, checks it against the published SHA-256, and then runs the normal setup
/// path (<c>--apply-update</c>, which runs <c>--install</c> elevated) from the new exe.
/// </summary>
internal static class Updater
{
    public const string Repo = "ric-v/open-azure-p2s-vpn-client";
    private const string LatestApi = $"https://api.github.com/repos/{Repo}/releases/latest";
    private const string DownloadPrefix = $"https://github.com/{Repo}/releases/download/";
    private const string ExeAsset = "P2SVpn.exe";
    private const string ShaAsset = "P2SVpn.exe.sha256";

    public static string UpdatesDir => Path.Combine(AppPaths.UserDir, "updates");

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("P2SVpn", Installer.Version));
        return c;
    }

    public static Version Current => Version.TryParse(Installer.Version, out var v) ? v : new Version(0, 0, 0);

    /// <summary>The latest release if it is newer than this app, otherwise null. Throws on network/API errors.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, LatestApi);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await Http.SendAsync(req, cts.Token);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;   // no published release yet
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
        var root = doc.RootElement;

        if (root.TryGetProperty("draft", out var d) && d.GetBoolean()) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) return null;

        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
        version = Normalize(version);
        if (version <= Normalize(Current)) return null;

        string? exe = null, sha = null;
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString();
            var url = a.GetProperty("browser_download_url").GetString();
            if (url is null || !url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) continue;
            if (name == ExeAsset) exe = url;
            else if (name == ShaAsset) sha = url;
        }
        if (exe is null || sha is null) return null;   // release still uploading, or not a P2S VPN build

        var notes = root.TryGetProperty("html_url", out var h) && h.GetString() is { } u
                    && u.StartsWith($"https://github.com/{Repo}/", StringComparison.Ordinal)
            ? u : $"https://github.com/{Repo}/releases";
        return new UpdateInfo(version, tag, exe, sha, notes);
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    /// <summary>Download and verify the new exe; returns its path. Throws if the checksum does not match.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<int>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(UpdatesDir);
        var shaText = await Http.GetStringAsync(info.ShaUrl, ct);
        var expected = shaText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant();
        if (expected is null || expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            throw new InvalidOperationException("The release's checksum file is not valid.");

        var dest = Path.Combine(UpdatesDir, $"P2SVpn-{info.Version}.exe");
        var part = dest + ".part";
        using (var resp = await Http.GetAsync(info.ExeUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var file = File.Create(part);
            var buf = new byte[81920];
            long done = 0;
            int n, last = -1;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await file.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (total > 0 && (int)(done * 100 / total) is var pct && pct != last) progress?.Report(last = pct);
            }
        }

        string actual;
        await using (var f = File.OpenRead(part))
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
        if (actual != expected)
        {
            try { File.Delete(part); } catch { }
            throw new InvalidOperationException("The downloaded file does not match the release checksum, so it was not installed.");
        }
        File.Move(part, dest, true);
        return dest;
    }

    /// <summary>Start the downloaded exe as the update helper. The caller must exit right after.</summary>
    public static void Launch(string exe) =>
        Process.Start(new ProcessStartInfo(exe, $"--apply-update {Environment.ProcessId}") { UseShellExecute = false });

    /// <summary>
    /// Runs in the downloaded exe (not elevated): wait for the old app to close, run setup
    /// elevated, then start the installed app again as the user.
    /// </summary>
    public static int ApplyUpdate(int parentPid)
    {
        if (parentPid > 0)
            try { using var parent = Process.GetProcessById(parentPid); parent.WaitForExit(15000); } catch { }

        var code = Installer.RunElevated("--install");
        // Install() reports its own errors; in every case reopen whatever is installed now. Do it
        // before any message: nobody may be there to close it, and the app renews VPN sign-ins.
        try { Process.Start(new ProcessStartInfo(AppPaths.InstalledExe) { UseShellExecute = true }); } catch { }
        if (code == -1)
            MessageBox.Show("The update was cancelled at the administrator prompt. P2S VPN was not changed.",
                AppPaths.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return code;
    }

    /// <summary>Remove downloads of earlier updates (best effort; a helper still running keeps its file).</summary>
    public static void CleanUp()
    {
        try
        {
            if (!Directory.Exists(UpdatesDir)) return;
            foreach (var f in Directory.GetFiles(UpdatesDir))
                try { File.Delete(f); } catch { }
        }
        catch { }
    }

    public static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
