using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace BackThread.Media;

public sealed record ResolvedDirectStream(
    Uri StreamUrl,
    string MimeType,
    string? Title,
    string? Artist,
    int? DurationSeconds,
    int StartSeconds,
    bool IsHls);

public interface IYouTubeStreamResolver
{
    bool IsAvailable { get; }
    string? BinaryPath { get; }
    Task<bool> EnsureInstalledAsync(CancellationToken ct);
    Task<ResolvedDirectStream?> ResolveAsync(Uri url, string? qualityCap, CancellationToken ct);
    Task<ResolvedDirectStream?> SearchAndResolveAsync(string query, string? qualityCap, CancellationToken ct);
}

/// <summary>
/// Resolves YouTube URLs or media search queries into credential-free HTTPS HLS/MP4 URLs
/// compatible with iOS 12 AVPlayer using local yt-dlp.exe (zero PC video bandwidth).
/// </summary>
public sealed class YtDlpStreamResolver : IYouTubeStreamResolver, IDisposable
{
    private const string DownloadUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(18);

    private readonly string defaultInstallPath;
    private readonly SemaphoreSlim installLock = new(1, 1);
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(45) };

    public YtDlpStreamResolver(string? appDataRoot = null)
    {
        string root = appDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BackThread");
        defaultInstallPath = Path.Combine(root, "tools", "yt-dlp.exe");
    }

    public string? BinaryPath => FindBinaryPath();
    public bool IsAvailable => BinaryPath is not null;

    private string? FindBinaryPath()
    {
        if (File.Exists(defaultInstallPath))
            return defaultInstallPath;

        string baseDir = AppContext.BaseDirectory;
        string[] localCandidates =
        [
            Path.Combine(baseDir, "tools", "yt-dlp.exe"),
            Path.Combine(baseDir, "yt-dlp.exe"),
        ];
        foreach (string candidate in localCandidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir, "yt-dlp.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    public async Task<bool> EnsureInstalledAsync(CancellationToken ct)
    {
        if (IsAvailable)
            return true;

        await installLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsAvailable)
                return true;

            string dir = Path.GetDirectoryName(defaultInstallPath)!;
            Directory.CreateDirectory(dir);
            string tempPath = defaultInstallPath + ".tmp";

            using var resp = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return false;

            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            if (new FileInfo(tempPath).Length < 1024 * 1024)
            {
                try { File.Delete(tempPath); } catch { }
                return false;
            }

            File.Move(tempPath, defaultInstallPath, overwrite: true);
            return File.Exists(defaultInstallPath);
        }
        catch
        {
            return false;
        }
        finally
        {
            installLock.Release();
        }
    }

    public Task<ResolvedDirectStream?> ResolveAsync(Uri url, string? qualityCap, CancellationToken ct)
    {
        int startSec = 0;
        if (YouTubeProvider.IsYouTubeUrl(url))
            YouTubeProvider.TryParseVideoId(url, out _, out startSec, out _);
        return ResolveTargetAsync(url.AbsoluteUri, qualityCap, startSec, ct);
    }

    public Task<ResolvedDirectStream?> SearchAndResolveAsync(string query, string? qualityCap, CancellationToken ct)
    {
        string trimmed = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return Task.FromResult<ResolvedDirectStream?>(null);
        return ResolveTargetAsync($"ytsearch1:{trimmed}", qualityCap, 0, ct);
    }

    private async Task<ResolvedDirectStream?> ResolveTargetAsync(string target, string? qualityCap, int startSeconds, CancellationToken ct)
    {
        string? exe = BinaryPath;
        if (exe is null && !await EnsureInstalledAsync(ct).ConfigureAwait(false))
            return null;

        exe = BinaryPath;
        if (exe is null)
            return null;

        // Primary pass: YouTube visionOS/HLS master manifest, or generic H.264/AAC MP4+HLS for social/direct platforms
        bool isYouTubeOrSearch = target.StartsWith("ytsearch1:", StringComparison.OrdinalIgnoreCase)
            || (Uri.TryCreate(target, UriKind.Absolute, out var targetUri) && YouTubeProvider.IsYouTubeUrl(targetUri));

        if (isYouTubeOrSearch)
        {
            string hlsFormat = BuildHlsFormatSelector(qualityCap);
            var hlsResult = await InvokeYtDlpAsync(exe, target, extraClient: null, formatSelector: hlsFormat, preferManifestUrl: true, startSeconds, ct).ConfigureAwait(false);
            if (hlsResult != null)
                return hlsResult;

            // Secondary fallback: progressive single-file H.264+AAC MP4 (e.g. itag 18 on android_vr)
            return await InvokeYtDlpAsync(
                exe,
                target,
                extraClient: "youtube:player_client=android_vr",
                formatSelector: "18/best[ext=mp4][vcodec^=avc1][acodec!=none]/best[ext=mp4][acodec!=none]",
                preferManifestUrl: false,
                startSeconds,
                ct).ConfigureAwait(false);
        }

        string genericFormat = BuildGenericFormatSelector(qualityCap);
        var genericPrimary = await InvokeYtDlpAsync(
            exe,
            target,
            extraClient: null,
            formatSelector: genericFormat,
            preferManifestUrl: false,
            startSeconds,
            ct).ConfigureAwait(false);
        if (genericPrimary != null)
            return genericPrimary;

        return await InvokeYtDlpAsync(
            exe,
            target,
            extraClient: null,
            formatSelector: "best[protocol^=m3u8]/best[ext=mp4]/best",
            preferManifestUrl: true,
            startSeconds,
            ct).ConfigureAwait(false);
    }

    private static string BuildHlsFormatSelector(string? qualityCap)
    {
        string lower = (qualityCap ?? "auto").Trim().ToLowerInvariant();
        return lower switch
        {
            "480p" => "231/230/best[protocol^=m3u8][vcodec^=avc1][height<=480]/best[ext=mp4][vcodec^=avc1][acodec!=none][height<=480]",
            "720p" => "232/311/231/230/best[protocol^=m3u8][vcodec^=avc1][height<=720]/best[ext=mp4][vcodec^=avc1][acodec!=none][height<=720]",
            _ => "270/312/232/311/231/230/best[protocol^=m3u8][vcodec^=avc1]/best[ext=mp4][vcodec^=avc1][acodec!=none]"
        };
    }

    private static string BuildGenericFormatSelector(string? qualityCap)
    {
        string lower = (qualityCap ?? "auto").Trim().ToLowerInvariant();
        return lower switch
        {
            "480p" => "best[ext=mp4][vcodec^=avc1][acodec!=none][height<=480]/best[protocol^=m3u8][vcodec^=avc1][height<=480]/best[ext=mp4][acodec!=none][height<=480]/best[ext=mp4][height<=480]/best[ext=mp4][acodec!=none]/best",
            "720p" => "best[ext=mp4][vcodec^=avc1][acodec!=none][height<=720]/best[protocol^=m3u8][vcodec^=avc1][height<=720]/best[ext=mp4][acodec!=none][height<=720]/best[ext=mp4][height<=720]/best[ext=mp4][acodec!=none]/best",
            _ => "best[ext=mp4][vcodec^=avc1][acodec!=none]/best[protocol^=m3u8][vcodec^=avc1]/best[ext=mp4][acodec!=none]/best[ext=mp4]/best"
        };
    }

    private static async Task<ResolvedDirectStream?> InvokeYtDlpAsync(
        string exePath,
        string target,
        string? extraClient,
        string formatSelector,
        bool preferManifestUrl,
        int startSeconds,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ResolveTimeout);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        psi.ArgumentList.Add("-4");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--ignore-config");
        psi.ArgumentList.Add("--socket-timeout");
        psi.ArgumentList.Add("10");
        if (!string.IsNullOrWhiteSpace(extraClient))
        {
            psi.ArgumentList.Add("--extractor-args");
            psi.ArgumentList.Add(extraClient);
        }
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(formatSelector);
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(title)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(uploader)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(duration)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(ext)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(protocol)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(manifest_url)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(url)s");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(target);

        using var proc = Process.Start(psi);
        if (proc is null)
            return null;

        try
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                return null;

            string[] lines = stdout.Replace("\r\n", "\n").Split('\n');
            if (lines.Length < 7)
                return null;

            string? title = CleanField(lines[0]);
            string? artist = CleanField(lines[1]);
            int? duration = int.TryParse(lines[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int durVal) ? durVal : null;
            string ext = lines[3].Trim().ToLowerInvariant();
            string proto = lines[4].Trim().ToLowerInvariant();
            string? manifestRaw = CleanField(lines[5]);
            string? directRaw = CleanField(lines[6]);

            // On visionOS/HLS formats, %(url)s is video-only segment playlist while %(manifest_url)s is the combined audio+video master manifest.
            string? chosenUrl = null;
            bool isHls = false;
            if (preferManifestUrl && !string.IsNullOrWhiteSpace(manifestRaw))
            {
                chosenUrl = manifestRaw;
                isHls = true;
            }
            else if (!preferManifestUrl && !string.IsNullOrWhiteSpace(directRaw))
            {
                chosenUrl = directRaw;
                isHls = ext == "m3u8" || proto.Contains("m3u8", StringComparison.Ordinal);
            }
            else if (!string.IsNullOrWhiteSpace(manifestRaw))
            {
                chosenUrl = manifestRaw;
                isHls = true;
            }
            else if (!string.IsNullOrWhiteSpace(directRaw) && !proto.Contains("m3u8", StringComparison.Ordinal))
            {
                chosenUrl = directRaw;
                isHls = false;
            }

            if (string.IsNullOrWhiteSpace(chosenUrl) ||
                !Uri.TryCreate(chosenUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(uri.UserInfo))
            {
                return null;
            }

            string mime = isHls ? "application/vnd.apple.mpegurl" : "video/mp4";
            return new ResolvedDirectStream(uri, mime, title, artist, duration, startSeconds, isHls);
        }
        catch
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            return null;
        }
    }

    private static string? CleanField(string raw)
    {
        string trimmed = raw.Trim();
        return string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "NA", StringComparison.Ordinal)
            ? null
            : trimmed;
    }

    public void Dispose()
    {
        installLock.Dispose();
        http.Dispose();
    }
}
