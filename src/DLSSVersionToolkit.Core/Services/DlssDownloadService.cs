namespace DLSSVersionToolkit.Core.Services;

using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DLSSVersionToolkit.Core.Models;

public class DlssRelease
{
    public string Tag { get; set; } = "";
    public string Version { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public DateTime PublishedAt { get; set; }
    public string Body { get; set; } = "";
}

public interface IDlssDownloadService
{
    Task<List<DlssRelease>> GetAvailableReleasesAsync(CancellationToken ct = default);
    Task<string?> DownloadLatestAsync(IProgress<int>? progress = null, CancellationToken ct = default);
    string? GetCachedDownloadPath();
    string? GetCachedSdkVersion();
    Task<UpgradeOperation?> SyncFromCachedSdkAsync(IProgress<int>? progress = null, CancellationToken ct = default,
        string? ngxRoot = null);
    /// <summary>Returns count of cached downloads and total size in bytes.</summary>
    (int Count, long TotalBytes) GetCacheInfo();
    /// <summary>Removes all cached downloads older than the latest N, keeping the most recent keepCount versions.</summary>
    void TrimCache(int keepCount = 3);
}

public class DlssDownloadService : IDlssDownloadService
{
    private static readonly HttpClient _http;
    private readonly string CacheDir;

    private readonly HttpClient _client;
    private readonly IAuthenticodeVerifier _authenticode;
    private readonly Func<string, string?> _readVersion;
    private static readonly string[] SdkDlls = ["nvngx_dlss.dll", "nvngx_dlssd.dll", "nvngx_dlssg.dll"];

    public DlssDownloadService(string? cacheDirectory = null)
        : this(cacheDirectory, _http, new WindowsAuthenticodeVerifier(), DllVersionReader.ReadFileVersion) { }

    internal DlssDownloadService(string? cacheDirectory, HttpClient client, IAuthenticodeVerifier authenticode,
        Func<string, string?> readVersion)
    {
        CacheDir = cacheDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DLSSVersionToolkit", "Downloads");
        _client = client;
        _authenticode = authenticode;
        _readVersion = readVersion;
    }

    static DlssDownloadService()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
    }

    private const string GitHubApiUrl = "https://api.github.com/repos/NVIDIA/DLSS/releases?per_page=10";
    private const string TagRoot = "https://raw.githubusercontent.com/NVIDIA/DLSS/";

    private string? _cachedDownloadPath;

    // Short-lived in-memory cache of the GitHub release list. ScanAsync runs on every app
    // launch (auto-scan) and previously hit the GitHub API each time — wasteful and prone to
    // rate-limiting / offline failures on the startup hot path. Cache the result for a TTL so
    // repeated scans within a session reuse it. Cleared implicitly when the process exits.
    private readonly object _releaseCacheLock = new();
    private List<DlssRelease>? _cachedReleases;
    private DateTime _cachedReleasesAt = DateTime.MinValue;
    private static readonly TimeSpan ReleaseCacheTtl = TimeSpan.FromMinutes(30);

    public async Task<List<DlssRelease>> GetAvailableReleasesAsync(CancellationToken ct = default)
    {
        // Serve from cache when fresh (avoids a GitHub round-trip on every scan/launch).
        lock (_releaseCacheLock)
        {
            if (_cachedReleases is not null && DateTime.UtcNow - _cachedReleasesAt < ReleaseCacheTtl)
                return new List<DlssRelease>(_cachedReleases);
        }

        var releases = await FetchReleasesFromGitHubAsync(ct);

        // Only cache a non-empty success — an empty list means the call failed (offline /
        // rate-limited), and we don't want to pin that failure for the whole TTL.
        if (releases.Count > 0)
        {
            lock (_releaseCacheLock)
            {
                _cachedReleases = new List<DlssRelease>(releases);
                _cachedReleasesAt = DateTime.UtcNow;
            }
        }
        return releases;
    }

    private async Task<List<DlssRelease>> FetchReleasesFromGitHubAsync(CancellationToken ct = default)
    {
        var releases = new List<DlssRelease>();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, GitHubApiUrl);
            request.Headers.Add("User-Agent", "DLSSVersionToolkit/2.0");
            request.Headers.Add("Accept", "application/vnd.github+json");

            using var response = await _client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(ct);
                Console.Error.WriteLine($"GitHub API error {response.StatusCode}: {errBody}");
                return releases;
            }

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            foreach (var item in json.RootElement.EnumerateArray())
            {
                var tag = item.TryGetProperty("tag_name", out var tagName) ? tagName.GetString() ?? "" : "";
                var version = tag.TrimStart('v');
                if (!DllVersionReader.IsValidVersion(version) || !Version.TryParse(version, out _) ||
                    (item.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) ||
                    (item.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True))
                    continue;
                var publishedAtStr = item.TryGetProperty("published_at", out var pa) ? pa.GetString() : "";
                var body = item.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
                DateTime.TryParse(publishedAtStr, out var publishedAt);

                releases.Add(new DlssRelease
                {
                    Tag = tag,
                    Version = version,
                    DownloadUrl = $"{TagRoot}{Uri.EscapeDataString(tag)}/lib/Windows_x86_64/rel/",
                    PublishedAt = publishedAt,
                    Body = body
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("Timeout fetching release list");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error fetching releases: {ex.Message}");
            releases.Clear();
        }

        return releases;
    }

    public async Task<string?> DownloadLatestAsync(IProgress<int>? progress = null, CancellationToken ct = default)
    {
        // Even a synchronous HTTP response must not run WinVerifyTrust or ZIP work on the UI thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        ct.ThrowIfCancellationRequested();
        var latest = FindLatestDownloadableRelease(await GetAvailableReleasesAsync(ct));
        if (latest == null) return null;

        var dest = Path.Combine(CacheDir, $"dlss-sdk-{latest.Version}.zip");
        if (OperationGuard.HasX64MainDll(dest, streamline: false) && HasFullSet(dest))
            return _cachedDownloadPath = dest;
        if (!OperationGuard.HasDiskSpace(CacheDir, 300L * 1024 * 1024))
        {
            Console.Error.WriteLine("Insufficient disk space for DLSS SDK download.");
            return null;
        }

        var stage = Path.Combine(CacheDir, $".stage-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(stage);
            var archive = Path.Combine(stage, "sdk.tmp");
            var buffer = new byte[81920];
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                for (var i = 0; i < SdkDlls.Length; i++)
                {
                    var name = SdkDlls[i];
                    var path = Path.Combine(stage, name);
                    using var request = new HttpRequestMessage(HttpMethod.Get, latest.DownloadUrl + name);
                    request.Headers.Add("User-Agent", "DLSSVersionToolkit/2.0");
                    using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    var expected = response.Content.Headers.ContentLength;
                    long received = 0;
                    await using (var input = await response.Content.ReadAsStreamAsync(ct))
                    await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        int count;
                        while ((count = await input.ReadAsync(buffer, ct)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, count), ct);
                            received += count;
                            if (expected > 0)
                                progress?.Report(Math.Min(99, (i * 100 + (int)(received * 100 / expected.Value)) / SdkDlls.Length));
                        }
                    }
                    if ((expected.HasValue && received != expected) || !OperationGuard.VerifyFile(path, received))
                        throw new InvalidDataException($"{name}: incomplete download.");
                    if (!OperationGuard.VerifyDllSignature(path))
                        throw new InvalidDataException($"{name}: not an x64 PE image.");
                    ct.ThrowIfCancellationRequested();
                    var signature = _authenticode.Verify(path);
                    ct.ThrowIfCancellationRequested();
                    if (!signature.IsValid)
                        throw new InvalidDataException($"{name}: Authenticode check failed: {signature.Detail}");
                    var version = _readVersion(path);
                    if (!DllVersionReader.IsValidVersion(version) || !Version.TryParse(version, out _) ||
                        VersionComparer.ParseLoose(version!) != VersionComparer.ParseLoose(latest.Version))
                        throw new InvalidDataException($"{name}: file version '{version}' does not match {latest.Tag}.");
                    await zip.CreateEntryFromFileAsync(path, "bin/x64/" + name, CompressionLevel.Fastest, ct);
                    File.Delete(path);
                }
            }
            ct.ThrowIfCancellationRequested();
            File.Move(archive, dest, overwrite: true);
            _cachedDownloadPath = dest;
            TrimCache(3);
            progress?.Report(100);
            return dest;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"DLSS SDK download failed: {ex.Message}");
            return null;
        }
        finally
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not clean up DLSS staging files: {ex.Message}");
            }
        }
    }

    // Online refresh upgrades old demo archives. Offline resolution still accepts legacy caches.
    private static bool HasFullSet(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            return SdkDlls.All(name => zip.GetEntry("bin/x64/" + name) is { Length: > 0 });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static DlssRelease? FindLatestDownloadableRelease(IEnumerable<DlssRelease> releases) =>
        releases.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.DownloadUrl));

    public string? GetCachedDownloadPath() => ResolveNewestCachedZip();

    /// <summary>Parses "dlss-sdk-310.7.0.zip" → "310.7.0"; null when not a cache zip name.</summary>
    public static string? ParseVersionFromZipName(string fileName)
    {
        if (!fileName.StartsWith("dlss-sdk-", StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return null;
        return fileName.Substring(9, fileName.Length - 9 - 4);
    }

    /// <summary>
    /// Session download first, else newest dlss-sdk-*.zip on disk by PARSED version.
    /// v0.0.43: same restart-amnesia bug class fixed for Streamline in v0.0.40 — the DLSS
    /// side still forgot its cache on every app restart (offline fallback and the pill's
    /// cached-version comparison both saw "no cache" despite the zip sitting on disk).
    /// </summary>
    private string? ResolveNewestCachedZip()
    {
        if (_cachedDownloadPath != null && File.Exists(_cachedDownloadPath)
            && OperationGuard.HasX64MainDll(_cachedDownloadPath, streamline: false))
            return _cachedDownloadPath;
        if (!Directory.Exists(CacheDir)) return null;
        return OrderCachedZipPathsNewestFirst(Directory.GetFiles(CacheDir, "dlss-sdk-*.zip"))
            .FirstOrDefault(path => OperationGuard.HasX64MainDll(path, streamline: false));
    }

    public string? GetCachedSdkVersion()
    {
        var zip = ResolveNewestCachedZip();
        return zip != null ? ParseVersionFromZipName(Path.GetFileName(zip)) : null;
    }

    public Task<UpgradeOperation?> SyncFromCachedSdkAsync(IProgress<int>? progress = null, CancellationToken ct = default,
        string? ngxRoot = null)
    {
        var zipPath = ResolveNewestCachedZip();
        if (zipPath == null)
        {
            Console.Error.WriteLine("No cached SDK download found.");
            return Task.FromResult<UpgradeOperation?>(null);
        }
        _cachedDownloadPath = zipPath;

        // One write-root rule for the whole app. A local ProgramData literal here ignored an
        // AppData-based NGX tree and any configured path — five copies of this existed.
        var ngxBasePath = NgxPathResolver.GetWritableBase(ngxRoot);
        if (string.IsNullOrEmpty(ngxBasePath))
            return Task.FromResult<UpgradeOperation?>(null);

        progress?.Report(0);
        var upgradeService = new UpgradeService(new NgxScanner(new NgxConfigParser()), new BackupService(), new VersionComparer());
        var result = upgradeService.SyncFromDlssSDK(_cachedDownloadPath, ngxBasePath);
        progress?.Report(100);
        return Task.FromResult<UpgradeOperation?>(result);
    }

    public (int Count, long TotalBytes) GetCacheInfo()
    {
        if (!Directory.Exists(CacheDir)) return (0, 0);
        var files = Directory.GetFiles(CacheDir, "dlss-sdk-*.zip").ToList();
        long total = files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
        return (files.Count, total);
    }

    /// <summary>
    /// Orders DLSS cache archive paths by parsed SDK version, newest first. Creation timestamps
    /// describe when an archive was copied into the cache, not whether its SDK is newer.
    /// </summary>
    public static IEnumerable<string> OrderCachedZipPathsNewestFirst(IEnumerable<string> paths) =>
        paths.OrderByDescending(path =>
            Version.TryParse(ParseVersionFromZipName(Path.GetFileName(path)) ?? "", out var version)
                ? version : new Version(0, 0));

    public void TrimCache(int keepCount = 3)
    {
        if (!Directory.Exists(CacheDir)) return;

        var files = OrderCachedZipPathsNewestFirst(Directory.GetFiles(CacheDir, "dlss-sdk-*.zip"))
            .Select(f => new FileInfo(f))
            .Where(fi => fi.Exists)
            .ToList();

        foreach (var file in files.Skip(keepCount))
        {
            try
            {
                if (_cachedDownloadPath == null || !string.Equals(file.FullName, Path.GetFullPath(_cachedDownloadPath), StringComparison.OrdinalIgnoreCase))
                    File.Delete(file.FullName);
            }
            catch { }
        }
    }

}
