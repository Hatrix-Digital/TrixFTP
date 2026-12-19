using System.Net.Http;
using System.Text.Json;

namespace TrixFTP.Services;

public sealed class UpdateInfo
{
    public bool Available { get; set; }
    public string Current { get; set; } = "";
    public string? Version { get; set; }
    public string? Release { get; set; }
    public string? Url { get; set; }
    public string? Asset { get; set; }
    public string? AssetUrl { get; set; }
    public string? Error { get; set; }
}

/// <summary>Checks GitHub Releases for a newer build and downloads the installer.</summary>
public sealed class Updater
{
    public const string Repo = "Hatrix-Digital/TrixFTP";
    private const string ApiLatest = "https://api.github.com/repos/" + Repo + "/releases/latest";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("TrixFTP-WinUI-Updater");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    public static int[] SplitVersion(string? v) =>
        System.Text.RegularExpressions.Regex.Replace(v ?? "", "^[^0-9]*", "")
            .Split(new[] { '.', '_', '+', '-' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, out int n) ? n : 0).ToArray();

    public static int CompareVersions(string? a, string? b)
    {
        var A = SplitVersion(a);
        var B = SplitVersion(b);
        int n = Math.Max(A.Length, B.Length);
        for (int i = 0; i < n; i++)
        {
            int d = (i < A.Length ? A[i] : 0) - (i < B.Length ? B[i] : 0);
            if (d != 0) return d;
        }
        return 0;
    }

    public static bool IsNewer(string? remote, string? current) => CompareVersions(remote, current) > 0;

    public async Task<UpdateInfo> CheckAsync(string currentVersion)
    {
        try
        {
            string json = await Http.GetStringAsync(ApiLatest).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            string name = root.TryGetProperty("name", out var nm) ? nm.GetString() ?? tag : tag;
            string url = root.TryGetProperty("html_url", out var hu) ? hu.GetString() ?? "" : "";
            var info = new UpdateInfo { Current = currentVersion, Url = url, Release = name };
            if (!IsNewer(tag, currentVersion)) return info;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                JsonElement? pick = null;
                foreach (var a in assets.EnumerateArray())
                {
                    string an = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (an.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !an.Contains("blockmap", StringComparison.OrdinalIgnoreCase) &&
                        an.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                    {
                        pick = a;
                        break;
                    }
                }
                if (pick == null)
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        string an = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        if (an.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !an.Contains("blockmap", StringComparison.OrdinalIgnoreCase))
                        {
                            pick = a;
                            break;
                        }
                    }
                }
                if (pick != null)
                {
                    info.Available = true;
                    info.Version = tag.TrimStart('v', 'V');
                    info.Asset = pick.Value.TryGetProperty("name", out var an2) ? an2.GetString() : null;
                    info.AssetUrl = pick.Value.TryGetProperty("browser_download_url", out var bu) ? bu.GetString() : null;
                }
            }
            return info;
        }
        catch (Exception ex)
        {
            return new UpdateInfo { Current = currentVersion, Error = ex.Message };
        }
    }

    public async Task<string> DownloadAsync(string url, string destPath, Action<int> onProgress, CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        byte[] buf = new byte[81920];
        long got = 0; int lastPct = -1; int read;
        while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            got += read;
            if (total > 0)
            {
                int pct = (int)Math.Min(100, got * 100 / total);
                if (pct != lastPct) { lastPct = pct; onProgress(pct); }
            }
        }
        onProgress(100);
        return destPath;
    }
}
