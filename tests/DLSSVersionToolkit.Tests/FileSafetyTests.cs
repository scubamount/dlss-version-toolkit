using DLSSVersionToolkit.Core.Models;
using DLSSVersionToolkit.Core.Services;

namespace DLSSVersionToolkit.Tests;

public class FileSafetyTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task CancelledWritePreservesOriginalAndRemovesTemporaryFile()
    {
        var path = Path.Combine(root, "storage.json");
        File.WriteAllText(path, "old");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AtomicFile.WriteAllTextAsync(path, "new", new CancellationToken(true)));
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(root));
    }

    [Fact]
    public async Task WhitelistSavesOriginalBytesAndWritesWithoutBom()
    {
        var path = Path.Combine(root, "ApplicationStorage.json");
        const string original = "{\"Disable_SR_Override\":true}";
        File.WriteAllText(path, original);
        var result = await new WhitelistService(root).ApplyWhitelistAsync();
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(original, File.ReadAllText(path + ".whitelist.bak"));
        Assert.Equal("{\"Disable_SR_Override\":false}"u8.ToArray(), File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhitelistAndUnlockKeepSeparateRollbackCopies(bool unlockFirst)
    {
        var path = Path.Combine(root, "ApplicationStorage.json");
        const string original = """{"Disable_SR_Override":true,"Applications":[{"Application":{"CmsId":23,"IsOpsSupported":false}}]}""";
        File.WriteAllText(path, original);
        var service = new WhitelistService(root);
        Assert.True((unlockFirst ? await service.UnlockUnsupportedGamesAsync() : await service.ApplyWhitelistAsync()).Success);
        var intermediate = File.ReadAllText(path);
        Assert.NotEqual(original, intermediate);
        Assert.True((unlockFirst ? await service.ApplyWhitelistAsync() : await service.UnlockUnsupportedGamesAsync()).Success);
        Assert.Equal(unlockFirst ? original : intermediate, File.ReadAllText(path + ".bak"));
        Assert.Equal(unlockFirst ? intermediate : original, File.ReadAllText(path + ".whitelist.bak"));
    }

    [Fact]
    public async Task UnlockReplacesStorageRatherThanTruncatingExistingReaders()
    {
        var path = Path.Combine(root, "ApplicationStorage.json");
        const string original = """{"Applications":[{"Application":{"CmsId":23,"DisplayName":"Game","IsOpsSupported":false}}]}""";
        File.WriteAllText(path, original);
        using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        var result = await new WhitelistService(root).UnlockUnsupportedGamesAsync();
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(original, await reader.ReadToEndAsync());
        Assert.Equal(original.Replace("false", "true"), File.ReadAllText(path));
        Assert.Equal(original, File.ReadAllText(path + ".bak"));
    }

    [Fact]
    public async Task FingerprintReplacementKeepsExistingReadersOnOldData()
    {
        var path = Path.Combine(root, "fingerprint.db");
        const string original = "<Disable_SR_Override>1</Disable_SR_Override>";
        File.WriteAllText(path, original);
        File.WriteAllText(Path.Combine(root, "ApplicationStorage.json"), "{}");
        using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        try
        {
            var result = await new WhitelistService(root).ApplyWhitelistAsync();
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(original, await reader.ReadToEndAsync());
            Assert.Equal(original.Replace("1", "0"), File.ReadAllText(path));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public void ManifestSaveReplacesRatherThanTruncates()
    {
        var service = new OverrideManifestService(new VersionComparer(), root);
        var path = Path.Combine(root, OverrideManifestService.ManifestFileName);
        File.WriteAllText(path, "{}");
        using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        service.Save(new OverrideManifest { LibraryPath = "updated" });
        Assert.Equal("{}", reader.ReadToEnd());
        Assert.Equal("updated", service.Load().LibraryPath);
    }

    [Fact]
    public async Task WhitelistBackupFailureLeavesLiveFileAlone()
    {
        var path = Path.Combine(root, "ApplicationStorage.json");
        const string original = "{\"Disable_SR_Override\":true}";
        File.WriteAllText(path, original);
        Directory.CreateDirectory(path + ".whitelist.bak");
        Assert.False((await new WhitelistService(root).ApplyWhitelistAsync()).Success);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"Overrides\":null}")]
    public void CorruptManifestIsPreservedEvenAcrossRepeatedFailures(string invalid)
    {
        var service = new OverrideManifestService(new VersionComparer(), root);
        var path = Path.Combine(root, OverrideManifestService.ManifestFileName);
        foreach (var text in new[] { invalid, "[" })
        {
            File.WriteAllText(path, text);
            Assert.Empty(service.Load().Overrides);
            Assert.False(File.Exists(path));
            Assert.Equal(text, File.ReadAllText(service.LastQuarantinedPath!));
        }
        service.Save(new OverrideManifest { LibraryPath = "recovered" });
        Assert.Equal("recovered", service.Load().LibraryPath);
        Assert.Equal(2, Directory.GetFiles(root, "*.corrupt-*").Length);
    }

    [Fact]
    public void ReadFailureBlocksSaveUntilSuccessfulReload()
    {
        var service = new OverrideManifestService(new VersionComparer(), root);
        var path = Path.Combine(root, OverrideManifestService.ManifestFileName);
        File.WriteAllText(path, "{\"LibraryPath\":\"original\"}");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Empty(service.Load().Overrides);
        Assert.Throws<IOException>(() => service.Save(new OverrideManifest()));
        Assert.Equal("original", service.Load().LibraryPath);
        service.Save(new OverrideManifest { LibraryPath = "new" });
        Assert.Equal("new", service.Load().LibraryPath);
    }

    [Fact]
    public void OlderProfileGainsMissingDriverSettingsWithoutRecapturingExistingValues()
    {
        var store = new DrsBaselineStore(root);
        store.EnsureCreated(trusted: true);
        var original = DrsBaselineStore.ManagedSettingIds[0];
        store.RecordIfAbsent("profile", new Dictionary<uint, uint?> { [original] = null });
        var missing = store.MissingIds("profile");
        Assert.DoesNotContain(original, missing);
        Assert.NotEmpty(missing);
        store.RecordIfAbsent("profile", DrsBaselineStore.ManagedSettingIds.ToDictionary(id => id, _ => (uint?)42));
        Assert.True(store.Flush());
        var reloaded = new DrsBaselineStore(root);
        var plan = DrsBaselineStore.PlanRestore(reloaded.Load(), "profile");
        Assert.Null(plan.Single(action => action.SettingId == original).Value);
        Assert.All(missing, id => Assert.Equal(42u, plan.Single(action => action.SettingId == id).Value));
        Assert.Empty(reloaded.MissingIds("profile"));
    }

    [Fact]
    public void FailedImportBackupPreservesOriginalAndRecordsNothing()
    {
        var manifest = new OverrideManifestService(new VersionComparer(), root);
        var source = Path.Combine(root, "nvngx_dlss.dll");
        File.WriteAllText(source, "new");
        var component = new ImportedComponent
        {
            DllName = Path.GetFileName(source), Version = "310.7.0", ComponentDir = "dlss", PackedFolder = "20317952"
        };
        var folder = NgxModelLayout.GetComponentFilesDir(root, component.ComponentDir, component.PackedFolder, false);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, NgxModelLayout.GetBinFileNames().First());
        File.WriteAllText(target, "original");
        var result = new LocalImportResult();
        var service = new LocalDllImportService(manifest);
        Assert.ThrowsAny<IOException>(() => service.WriteComponent(component, source, root, source, false, false, result));
        Assert.Equal("original", File.ReadAllText(target));
        Assert.Empty(manifest.Load().Overrides);
        Assert.False(result.Landed);
    }

    [Fact]
    public void FailedSecondImportWriteStillRecordsTheFirstAndItsBackup()
    {
        var manifest = new OverrideManifestService(new VersionComparer(), root);
        var source = Path.Combine(root, "nvngx_dlss.dll");
        File.WriteAllText(source, "new");
        var component = new ImportedComponent
        {
            DllName = Path.GetFileName(source), Version = "310.7.0", ComponentDir = "dlss", PackedFolder = "20317952"
        };
        var folder = NgxModelLayout.GetComponentFilesDir(root, component.ComponentDir, component.PackedFolder, false);
        Directory.CreateDirectory(folder);
        var bins = NgxModelLayout.GetBinFileNames().Select(name => Path.Combine(folder, name)).ToArray();
        File.WriteAllText(bins[0], "original");
        Directory.CreateDirectory(bins[1]);
        var backup = Path.Combine(root, "backup");
        var result = new LocalImportResult();
        var service = new LocalDllImportService(manifest);
        var failure = Record.Exception(() => service.WriteComponent(component, source, root, backup, false, false, result));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Equal("new", File.ReadAllText(bins[0]));
        Assert.Equal("original", File.ReadAllText(Path.Combine(backup, Path.GetRelativePath(root, bins[0]))));
        Assert.Equal(component.DllName, Assert.Single(manifest.Load().Overrides).DllName);
        Assert.Equal(1, result.TotalFilesWrittenFromComponents);
        Assert.Contains(backup, result.PartialImportDetail);
        Assert.Contains("1 file", result.PartialImportDetail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetryingFailedRollbackRecoversTheOriginalReleaseBeforeTakingAnotherBackup(bool hasOlderRelease)
    {
        var current = Directory.CreateDirectory(Path.Combine(root, "310.10.0")).FullName;
        var older = Path.Combine(root, "310.9.0");
        if (hasOlderRelease)
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(older).FullName, "file"), "older");
        var backup = Directory.CreateDirectory(Path.Combine(root, "backup")).FullName;
        File.WriteAllText(Path.Combine(current, "file"), "original");
        File.WriteAllText(Path.Combine(backup, "file"), "replacement");
        var locked = true;
        var service = new BackupService((from, to) =>
        {
            if (locked && to == current) throw new IOException("destination locked");
            Directory.Move(from, to);
        });
        Assert.False(service.RestoreBackup(backup, current));
        Assert.False(Directory.Exists(current));
        Assert.Null(service.PrepareRestoreTarget(root));
        locked = false;
        var target = service.PrepareRestoreTarget(root);
        Assert.Null(service.UnrestoredFolder);
        Assert.Equal(current, target);
        Assert.Equal("original", File.ReadAllText(Path.Combine(target, "file")));
        Assert.True(service.RestoreBackup(backup, target));
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(current, "file")));
        if (hasOlderRelease)
            Assert.Equal("older", File.ReadAllText(Path.Combine(older, "file")));
    }

    [Fact]
    public void FailedRollbackReportsWhereTheUnrestoredFolderWasLeft()
    {
        var current = Directory.CreateDirectory(Path.Combine(root, "live")).FullName;
        var backup = Directory.CreateDirectory(Path.Combine(root, "backup")).FullName;
        File.WriteAllText(Path.Combine(current, "file"), "original");
        File.WriteAllText(Path.Combine(backup, "file"), "replacement");
        var service = new BackupService((from, to) =>
        {
            if (to == current) throw new IOException("destination locked");
            Directory.Move(from, to);
        });
        Assert.False(service.RestoreBackup(backup, current));
        Assert.Equal("original", File.ReadAllText(Path.Combine(service.UnrestoredFolder!, "file")));
        Assert.False(service.RestoreBackup("", current));
        Assert.Null(service.UnrestoredFolder);
    }
}
