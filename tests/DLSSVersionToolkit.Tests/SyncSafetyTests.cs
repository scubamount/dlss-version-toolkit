using DLSSVersionToolkit.Core.Models;
using DLSSVersionToolkit.Core.Services;

namespace DLSSVersionToolkit.Tests;

public class SyncSafetyTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    private sealed class Rows(params DLSSVersionEntry[] entries) : INgxScanner
    {
        public List<DLSSVersionEntry> Scan(string path) => entries.ToList();
        public List<DLSSVersionEntry> Scan(string path, List<string> errors) => Scan(path);
    }

    private sealed class Snapshot : IBackupService
    {
        public string CreateBackup(string path, string parent, bool deferCleanup = false) => path;
        public bool VerifyBackup(string path, int count = -1) => true;
        public bool RestoreBackup(string backup, string path) => throw new InvalidOperationException("Unexpected rollback");
        public int CleanupOldBackups(string parent, int keepCount) => 0;
    }

    private static byte[] Image()
    {
        var data = new byte[2048];
        data[0] = (byte)'M'; data[1] = (byte)'Z'; data[0x3c] = 128;
        data[128] = (byte)'P'; data[129] = (byte)'E'; data[132] = 0x64; data[133] = 0x86;
        return data;
    }

    [Fact]
    public void ScanPutsActiveVersionFirstAcrossFolderSchemes()
    {
        foreach (var name in new[] { "310.9.0", "20318080", "310.10.0" })
            root.CreateSubdirectory(Path.Combine(NgxScanner.ReleaseSubPath, name));
        var rows = new NgxScanner(new NgxConfigParser()).Scan(root.FullName);
        Assert.Equal(new[] { "310.10.0", "310.9.0", "20318080" }, rows.Select(row => Path.GetFileName(row.Path)));
    }

    [Fact]
    public void SyncFillsOnlyMissingFilesInTheActiveFolderAndReportsPluginFailure()
    {
        var active = root.CreateSubdirectory("310.10.0").FullName;
        var old = root.CreateSubdirectory("310.9.0").FullName;
        var source = root.CreateSubdirectory("sdk").FullName;
        const string main = "nvngx_dlss.dll", companion = "nvngx_dlssg.dll", missing = "nvngx_dlssd.dll";
        const string config = "nvngx_package_config.txt";
        foreach (var name in new[] { main, companion, missing }) File.WriteAllBytes(Path.Combine(source, name), Image());
        foreach (var name in new[] { main, companion, config }) File.WriteAllText(Path.Combine(active, name), "keep");
        File.WriteAllText(Path.Combine(source, config), "old config");
        var plugin = NgxModelLayout.StreamlinePluginDirByDll.Keys.First();
        File.WriteAllText(Path.Combine(source, plugin), "invalid");
        var rows = new Rows(new() { Source = "NGX_Release", Path = old, DLSS = "311.0" },
            new() { Source = "NGX_Release", Path = active, DLSS = "310.10" });
        var service = new UpgradeService(rows, new Snapshot(), new VersionComparer());
        var result = service.SyncToNGX(source, "StreamlineSDK", NgxPathResolver.WriteRoots.First());
        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(active, result.TargetPath);
        Assert.Equal(missing, Assert.Single(result.FilesCopied));
        Assert.Equal(Image(), File.ReadAllBytes(Path.Combine(active, missing)));
        foreach (var name in new[] { main, companion, config }) Assert.Equal("keep", File.ReadAllText(Path.Combine(active, name)));
        Assert.Contains(result.Warnings, warning => warning.Contains(plugin));
        Assert.Contains(result.Warnings, warning => warning.Contains(companion));
        Assert.Empty(Directory.GetFiles(old));
    }

    [Fact]
    public void StagingKeepsNewerCompanionAndVerifiesOnlyWrittenFiles()
    {
        var live = root.CreateSubdirectory("310.10.0").FullName;
        var staging = root.CreateSubdirectory("311.0").FullName;
        const string main = "nvngx_dlss.dll", companion = "nvngx_dlssg.dll";
        File.WriteAllBytes(Path.Combine(staging, main), Image());
        File.WriteAllBytes(Path.Combine(staging, companion), Image());
        var installed = Path.Combine(live, companion);
        File.Copy(typeof(SyncSafetyTests).Assembly.Location, installed);
        var original = File.ReadAllBytes(installed);
        var rows = new Rows(new() { Source = "NGX_Release", Path = live, DLSS = "310.10" },
            new() { Source = "NGX_Staging", Path = staging, DLSS = "311.0" });
        var result = new UpgradeService(rows, new Snapshot(), new VersionComparer())
            .UpgradeFromStaging(NgxPathResolver.WriteRoots.First());
        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(main, Assert.Single(result.FilesCopied));
        Assert.Equal(original, File.ReadAllBytes(installed));
        Assert.Contains(result.Warnings, warning => warning.Contains(companion));
    }
}
