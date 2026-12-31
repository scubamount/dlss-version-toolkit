using System.IO.Compression;
using System.Net;
using DLSSVersionToolkit.Core.Services;

namespace DLSSVersionToolkit.Tests;

public class DownloadSafetyTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    private sealed class Payloads(string failure) : HttpMessageHandler, IAuthenticodeVerifier
    {
        public readonly List<string> Requests = new();
        public readonly List<string> Verified = new();
        public readonly List<TaskScheduler> VerificationSchedulers = new();
        public AuthenticodeResult Verify(string path)
        {
            VerificationSchedulers.Add(TaskScheduler.Current);
            Verified.Add(Path.GetFileName(path));
            return new() { IsValid = failure != "signature" || Verified.Count != 3 };
        }
        public string? FileVersion(string path) => Path.GetFileName(path) != "nvngx_dlssg.dll" ? "310.10.0.0" : failure switch
        {
            "version" => "310.9.0.0",
            "missing version" => null,
            _ => "310.10.0"
        };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/releases"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                    [{"tag_name":"v311.0","draft":true},{"tag_name":"v310.11","prerelease":true},{"tag_name":""},{"tag_name":"v310.10.0"}]
                    """) });
            Requests.Add(path);
            var data = new byte[2048];
            data[0] = (byte)'M'; data[1] = (byte)'Z'; data[0x3c] = 128;
            data[128] = (byte)'P'; data[129] = (byte)'E'; data[132] = 0x64; data[133] = 0x86;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            if (Requests.Count == 3)
            {
                if (failure == "missing") response.StatusCode = HttpStatusCode.NotFound;
                if (failure == "architecture") data[133] = 0;
                if (failure == "short") response.Content.Headers.ContentLength = data.Length + 1;
            }
            return Task.FromResult(response);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("signature")]
    [InlineData("version")]
    [InlineData("missing version")]
    [InlineData("architecture")]
    [InlineData("short")]
    public async Task RejectedLastDllCannotBeInstalledByOfflineFallback(string failure)
    {
        var handler = new Payloads(failure);
        using var http = new HttpClient(handler);
        var service = new DlssDownloadService(root, http, handler, handler.FileVersion);
        Assert.Null(await service.DownloadLatestAsync());
        Assert.Equal(3, handler.Requests.Count);
        Assert.Null(service.GetCachedDownloadPath());
        Assert.Null(await service.SyncFromCachedSdkAsync());
        Assert.Null(new DlssDownloadService(root).GetCachedDownloadPath());
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    private sealed class Reports(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    [Fact]
    public async Task CancellationDuringVerificationNeverReportsCompletionOrPublishes()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Payloads("");
        using var http = new HttpClient(handler);
        var service = new DlssDownloadService(root, http, handler, path =>
        {
            if (handler.Verified.Count == 3) cancellation.Cancel();
            return handler.FileVersion(path);
        });
        var reports = new List<int>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DownloadLatestAsync(new Reports(reports.Add), cancellation.Token));
        Assert.NotEmpty(reports);
        Assert.DoesNotContain(100, reports);
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public async Task DownloadVerifiesDllsOffTheCallingScheduler()
    {
        var handler = new Payloads("");
        using var http = new HttpClient(handler);
        var service = new DlssDownloadService(root, http, handler, handler.FileVersion);
        var caller = new ConcurrentExclusiveSchedulerPair();
        try
        {
            var path = await Task.Factory.StartNew(() => service.DownloadLatestAsync(),
                CancellationToken.None, TaskCreationOptions.None, caller.ExclusiveScheduler).Unwrap();
            Assert.NotNull(path);
            Assert.Equal(3, handler.VerificationSchedulers.Count);
            Assert.DoesNotContain(caller.ExclusiveScheduler, handler.VerificationSchedulers);
        }
        finally { caller.Complete(); }
    }

    [Fact]
    public async Task StableTagPublishesAllThreeVerifiedDllsTogether()
    {
        var handler = new Payloads("");
        using var http = new HttpClient(handler);
        var service = new DlssDownloadService(root, http, handler, handler.FileVersion);
        var reports = new List<int>();
        var path = await service.DownloadLatestAsync(new Reports(reports.Add));
        Assert.Equal(100, reports.Last());
        Assert.Equal(Path.Combine(root, "dlss-sdk-310.10.0.zip"), path);
        var names = new[] { "nvngx_dlss.dll", "nvngx_dlssd.dll", "nvngx_dlssg.dll" };
        Assert.Equal(names, handler.Verified);
        Assert.Equal(names.Select(n => $"/NVIDIA/DLSS/v310.10.0/lib/Windows_x86_64/rel/{n}"), handler.Requests);
        using var zip = ZipFile.OpenRead(path!);
        Assert.Equal(names.Select(n => "bin/x64/" + n), zip.Entries.Select(e => e.FullName));
    }

    [Fact]
    public async Task RetentionCannotPruneTheCurrentDownloadThroughARelativeCachePath()
    {
        var handler = new Payloads("");
        using var http = new HttpClient(handler);
        var service = new DlssDownloadService(Path.GetRelativePath(Environment.CurrentDirectory, root),
            http, handler, handler.FileVersion);
        var active = await service.DownloadLatestAsync();
        Assert.NotNull(active);
        File.WriteAllText(Path.Combine(root, "dlss-sdk-311.0.zip"), "newer");
        service.TrimCache(1);
        Assert.True(File.Exists(active));
    }

    [Fact]
    public async Task FailedRefreshPreservesExistingOfflineDemo()
    {
        var handler = new Payloads("signature");
        using var http = new HttpClient(handler);
        var path = Path.Combine(root, "dlss-sdk-310.10.0.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var entry = zip.CreateEntry("demo/nvngx_dlss.dll").Open();
            var data = new byte[2048];
            data[0] = (byte)'M'; data[1] = (byte)'Z'; data[0x3c] = 128;
            data[128] = (byte)'P'; data[129] = (byte)'E'; data[132] = 0x64; data[133] = 0x86;
            entry.Write(data);
        }
        var original = File.ReadAllBytes(path);
        var service = new DlssDownloadService(root, http, handler, handler.FileVersion);
        Assert.Null(await service.DownloadLatestAsync());
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(path, new DlssDownloadService(root).GetCachedDownloadPath());
    }
}
