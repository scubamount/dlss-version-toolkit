using System.IO;
using DLSSVersionToolkit.Core.Services;

namespace DLSSVersionToolkit.Tests;

/// <summary>
/// Tests for the comprehensive Update-All fix (v0.0.36): version is read from the DLL's
/// FileVersionInfo (not a nonexistent package config), the DLSS demo layout
/// (DLSS_Sample_App/bin/ngx_dlss_demo/) is recognized, and the Streamline SDK is the
/// comprehensive 4-DLL source. These tests cover the platform-agnostic pieces; the actual
/// FileVersionInfo read is exercised by CI on windows-latest against real DLLs at runtime.
/// </summary>
public class ComprehensiveUpdateTests
{
    [Fact]
    public void NativeVersion_WithBuildLabelAndLongPath_UsesNumericResource()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(Environment.SystemDirectory, "msvcrt.dll");
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(source);
            var expected = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
            var folder = root.CreateSubdirectory(Path.Combine(new string('a', 136), new string('b', 136)));
            var path = Path.Combine(folder.FullName, "nvngx_dlss.dll");
            File.Copy(source, path);
            Assert.Equal(expected, DllVersionReader.ReadFileVersion(source));
            Assert.Equal(expected, new NgxConfigParser().Parse(folder.FullName).DLSS);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void LockedCompanion_DoesNotLeaveHalfAnUpdate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "NVIDIA", "NGX", $"test-{Guid.NewGuid():N}");
        var target = Directory.CreateDirectory(Path.Combine(root, NgxScanner.ReleaseSubPath, "310.7.0"));
        var sdk = Directory.CreateDirectory(Path.Combine(root, "sdk"));
        try
        {
            const string sr = "nvngx_dlss.dll", fg = "nvngx_dlssg.dll";
            var main = Path.Combine(target.FullName, sr);
            var companion = Path.Combine(target.FullName, fg);
            File.WriteAllText(main, "previous SR");
            File.WriteAllText(companion, "previous FG");
            foreach (var dll in new[] { sr, fg })
                File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), Path.Combine(sdk.FullName, dll));
            var service = new UpgradeService(new NgxScanner(new NgxConfigParser()), new BackupService(), new VersionComparer());
            using var locked = File.Open(companion, FileMode.Open, FileAccess.Read, FileShare.Read);
            var op = service.SyncToNGX(sdk.FullName, "StreamlineSDK", root);
            Assert.Equal("previous SR", File.ReadAllText(main));
            Assert.Equal("previous FG", File.ReadAllText(companion));
            Assert.Equal(DLSSVersionToolkit.Core.Models.OperationStatus.RolledBack, op.Status);
        }
        finally { Directory.Delete(root, true); }
    }
    // --- DllVersionReader: graceful handling of missing / no-version files ---

    [Fact]
    public void ReadFileVersion_MissingFile_ReturnsNull()
    {
        Assert.Null(DllVersionReader.ReadFileVersion(Path.Combine(Path.GetTempPath(), "does-not-exist-xyz.dll")));
    }

    [Fact]
    public void ReadFileVersion_NullOrEmptyPath_ReturnsNull()
    {
        Assert.Null(DllVersionReader.ReadFileVersion(""));
        Assert.Null(DllVersionReader.ReadFileVersion(null!));
    }

    [Fact]
    public void ReadDlssVersionFromFolder_MissingFolder_ReturnsNull()
    {
        Assert.Null(DllVersionReader.ReadDlssVersionFromFolder(Path.Combine(Path.GetTempPath(), "no-such-folder-xyz")));
    }

    [Fact]
    public void ReadDlssVersionFromFolder_FolderWithoutDll_ReturnsNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dlsstest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // A folder with some other file but no nvngx_dlss.dll
            File.WriteAllText(Path.Combine(dir, "readme.txt"), "x");
            Assert.Null(DllVersionReader.ReadDlssVersionFromFolder(dir));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ReadFileVersion_NonPeFile_ReturnsNullGracefully()
    {
        // A text file named like a DLL must not throw — FileVersionInfo returns empty fields.
        var dir = Path.Combine(Path.GetTempPath(), $"dlsstest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var fake = Path.Combine(dir, "nvngx_dlss.dll");
            File.WriteAllText(fake, "not a real PE");
            // Should not throw; returns null (no version resource) on a non-PE file.
            var result = DllVersionReader.ReadFileVersion(fake);
            Assert.Null(result);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ReadComponentVersion_MissingDll_ReturnsNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dlsstest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Null(DllVersionReader.ReadComponentVersion(dir, "nvngx_dlssg.dll"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ReadComponentVersion_MissingFolder_ReturnsNull()
    {
        Assert.Null(DllVersionReader.ReadComponentVersion(
            Path.Combine(Path.GetTempPath(), "no-such-xyz"), "nvngx_dlss.dll"));
    }

    [Fact]
    public void NgxConfigParser_NoConfigNoDll_ReportsAbsent()
    {
        // A version folder with no config and no DLL must parse cleanly (not crash) and report
        // the ABSENT code — v0.68 split "no file here" ("—") from "file present but unreadable"
        // ("Unknown"), which used to be the same string.
        var dir = Path.Combine(Path.GetTempPath(), $"dlsstest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var result = new NgxConfigParser().Parse(dir);
            Assert.Equal(NgxConfigParser.VersionAbsent, result.DLSS);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void NgxConfigParser_StaleConfigIsNotAVersion_WhenNoDllPresent()
    {
        // INVERTED IN v0.68. This test previously asserted the defect: with a config naming
        // dlss 310.6.0.0 and no DLL on disk, the parser reported 310.6.0.0 — a version for a
        // file that does not exist. That is precisely what put phantom 310.6.0.0 cells in the
        // INSTALLED VERSIONS grid. The config is activation state; only DLL bytes are versions.
        var dir = Path.Combine(Path.GetTempPath(), $"dlsstest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "nvngx_package_config.txt"), "dlss, 310.6.0.0\n");
            var result = new NgxConfigParser().Parse(dir);

            Assert.Equal(NgxConfigParser.VersionAbsent, result.DLSS);
            Assert.True(result.ConfigNamesComponents);   // still visible as activation state
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}

/// <summary>
/// Tests for the v0.0.38 fixes: preset-selection persistence (fixes "resets to Preset L on
/// relaunch"), the FG multiplier default change (4x → 6x, matching the NVIDIA App default),
/// and the shared NGX path resolver (explicit → registry → defaults).
/// </summary>
public class PresetPersistenceAndPathsTests
{
    // --- FG multiplier default (issue #2) ---

    [Fact]
    public void FrameGenMultiplierDefault_Is6x()
    {
        // v0.0.38: default aligned with the NVIDIA App's "Dynamic, up to 6x" (was 4x).
        Assert.Equal(6, DLSSVersionToolkit.Core.Models.DlssPresetDisplay.FrameGenMultiplierDefault);
        // And 6x must remain a selectable option so the default is always in the dropdown.
        Assert.Contains(6, DLSSVersionToolkit.Core.Models.DlssPresetDisplay.FrameGenMultipliers);
    }

    // --- PresetSelectionPersistence: round-trip (issue #3) ---

    [Fact]
    public void PresetSelection_RoundTrips_ThroughAppSettings()
    {
        var settings = new DLSSVersionToolkit.Core.Models.AppSettings();
        PresetSelectionPersistence.ApplyTo(settings,
            srPreset: DLSSVersionToolkit.Core.Models.DlssPreset.K,
            rrPreset: DLSSVersionToolkit.Core.Models.DlssPreset.E,
            fgPreset: DLSSVersionToolkit.Core.Models.DlssPreset.B,
            fgMode: DLSSVersionToolkit.Core.Models.DlssgMode.Dynamic,
            fgMultiplier: 6);

        Assert.Equal(DLSSVersionToolkit.Core.Models.DlssPreset.K, PresetSelectionPersistence.ParsePreset(settings.SelectedSrPreset));
        Assert.Equal(DLSSVersionToolkit.Core.Models.DlssPreset.E, PresetSelectionPersistence.ParsePreset(settings.SelectedRrPreset));
        Assert.Equal(DLSSVersionToolkit.Core.Models.DlssPreset.B, PresetSelectionPersistence.ParsePreset(settings.SelectedFgPreset));
        Assert.Equal(DLSSVersionToolkit.Core.Models.DlssgMode.Dynamic, PresetSelectionPersistence.ParseMode(settings.SelectedFgMode));
        Assert.Equal(6, PresetSelectionPersistence.ParseMultiplier(settings.SelectedFgMultiplier));
    }

    [Fact]
    public void PresetSelection_EmptyOrUnknown_ReturnsNull_SoDefaultsAreKept()
    {
        // Empty = never saved (fresh install / pre-v0.0.38 settings.json) → keep defaults.
        Assert.Null(PresetSelectionPersistence.ParsePreset(""));
        Assert.Null(PresetSelectionPersistence.ParsePreset(null));
        Assert.Null(PresetSelectionPersistence.ParsePreset("ZZ_not_a_preset"));
        // Numeric garbage must not map to an undefined enum value.
        Assert.Null(PresetSelectionPersistence.ParsePreset("999"));

        Assert.Null(PresetSelectionPersistence.ParseMode(""));
        Assert.Null(PresetSelectionPersistence.ParseMode("Sideways"));

        // 0 = "not saved" sentinel; out-of-range values rejected.
        Assert.Null(PresetSelectionPersistence.ParseMultiplier(0));
        Assert.Null(PresetSelectionPersistence.ParseMultiplier(1));
        Assert.Null(PresetSelectionPersistence.ParseMultiplier(99));
    }

    [Fact]
    public void PresetSelection_ParseIsCaseInsensitive()
    {
        Assert.Equal(DLSSVersionToolkit.Core.Models.DlssPreset.K, PresetSelectionPersistence.ParsePreset("k"));
        Assert.Equal(DLSSVersionToolkit.Core.Models.DlssPreset.Latest, PresetSelectionPersistence.ParsePreset("latest"));
        Assert.Equal(DLSSVersionToolkit.Core.Models.DlssgMode.Dynamic, PresetSelectionPersistence.ParseMode("DYNAMIC"));
    }

    [Fact]
    public async Task PresetSelection_SurvivesSettingsJsonRoundTrip()
    {
        // Full JSON serialize → deserialize round-trip (same path SettingsService uses),
        // proving pre-v0.0.38 settings.json (missing the new fields) also loads cleanly.
        var settings = new DLSSVersionToolkit.Core.Models.AppSettings();
        PresetSelectionPersistence.ApplyTo(settings,
            DLSSVersionToolkit.Core.Models.DlssPreset.K,
            DLSSVersionToolkit.Core.Models.DlssPreset.E,
            DLSSVersionToolkit.Core.Models.DlssPreset.B,
            DLSSVersionToolkit.Core.Models.DlssgMode.Dynamic, 6);

        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        var loaded = System.Text.Json.JsonSerializer.Deserialize<DLSSVersionToolkit.Core.Models.AppSettings>(json)!;
        Assert.Equal("K", loaded.SelectedSrPreset);
        Assert.Equal(6, loaded.SelectedFgMultiplier);

        // Old settings.json without the new fields → defaults (empty/0) → parse to null.
        var legacy = System.Text.Json.JsonSerializer.Deserialize<DLSSVersionToolkit.Core.Models.AppSettings>("{\"NgxBasePath\":\"\"}")!;
        Assert.Null(PresetSelectionPersistence.ParsePreset(legacy.SelectedSrPreset));
        Assert.Null(PresetSelectionPersistence.ParseMultiplier(legacy.SelectedFgMultiplier));
        await Task.CompletedTask;
    }

    // --- NgxPathResolver (issue #4a) ---

    [Fact]
    public void NgxPathResolver_ExplicitPathIsFirst_AndDeduplicated()
    {
        var explicitPath = Path.Combine(Path.GetTempPath(), "custom-ngx");
        var candidates = NgxPathResolver.GetCandidatePaths(explicitPath);

        Assert.Equal(explicitPath, candidates[0]);
        // Passing the same explicit path twice through defaults must not duplicate.
        Assert.Equal(candidates.Count, candidates.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void NgxPathResolver_NoExplicitPath_StillReturnsDefaults()
    {
        var candidates = NgxPathResolver.GetCandidatePaths(null);
        // On any OS the two SpecialFolder-derived defaults must be present (non-empty list).
        Assert.NotEmpty(candidates);
        Assert.All(candidates, c => Assert.False(string.IsNullOrWhiteSpace(c)));
    }

    [Fact]
    public void NgxPathResolver_RegistryProbe_NeverThrows()
    {
        // On non-Windows (and on Windows without an NVIDIA driver) this must return an empty
        // list rather than throwing — the resolver is called on every scan.
        var ex = Record.Exception(() => NgxPathResolver.GetRegistryNgxPaths());
        Assert.Null(ex);
    }
}

/// <summary>
/// Tests for the v0.0.39 profile-index cache (fast Apply/Update All). The index stores the
/// game-profile names + the driver version it was built against; a driver change silently
/// invalidates it so the next apply falls back to a full scan and rebuilds.
/// </summary>
public class ProfileIndexTests
{
    private static string TempIndexPath() =>
        Path.Combine(Path.GetTempPath(), $"dlsstest_index_{Guid.NewGuid():N}.json");

    [Fact]
    public void Index_RoundTrips_WhenDriverVersionMatches()
    {
        var path = TempIndexPath();
        try
        {
            ProfileIndexStore.Save(new ProfileIndex
            {
                DriverVersion = "572.16",
                IndexedAt = DateTime.UtcNow,
                GameProfileNames = new List<string> { "Cyberpunk 2077", "Alan Wake 2" }
            }, path);

            var loaded = ProfileIndexStore.LoadValid("572.16", path);
            Assert.NotNull(loaded);
            Assert.Equal(2, loaded!.GameProfileNames.Count);
            Assert.Contains("Cyberpunk 2077", loaded.GameProfileNames);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void Index_Invalidated_OnDriverVersionMismatch()
    {
        var path = TempIndexPath();
        try
        {
            ProfileIndexStore.Save(new ProfileIndex
            {
                DriverVersion = "572.16",
                GameProfileNames = new List<string> { "Cyberpunk 2077" }
            }, path);

            // Driver upgraded — index must be treated as absent, forcing a full rescan.
            Assert.Null(ProfileIndexStore.LoadValid("580.01", path));
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void Index_MissingCorruptOrEmpty_ReturnsNull()
    {
        // Missing file.
        Assert.Null(ProfileIndexStore.LoadValid("572.16", TempIndexPath()));

        // Corrupt JSON.
        var corrupt = TempIndexPath();
        try
        {
            File.WriteAllText(corrupt, "{not json!");
            Assert.Null(ProfileIndexStore.LoadValid("572.16", corrupt));
        }
        finally { try { File.Delete(corrupt); } catch { } }

        // Empty name list — useless index, treat as absent.
        var empty = TempIndexPath();
        try
        {
            ProfileIndexStore.Save(new ProfileIndex { DriverVersion = "572.16" }, empty);
            Assert.Null(ProfileIndexStore.LoadValid("572.16", empty));
        }
        finally { try { File.Delete(empty); } catch { } }
    }
}

/// <summary>
/// Tests for the v0.0.40 Streamline staleness fixes: cached-zip version parsing must be
/// filename-shape-safe (it now backs the restart-surviving cache resolution that feeds both
/// the hero display and SyncFromCachedSdkAsync).
/// </summary>
public class StreamlineVersionTests
{
    [Fact]
    public void ParseVersionFromZipName_ValidAndInvalidShapes()
    {
        Assert.Equal("2.12.0", StreamlineDownloadService.ParseVersionFromZipName("streamline-sdk-2.12.0.zip"));
        Assert.Equal("2.12.0", StreamlineDownloadService.ParseVersionFromZipName("streamline-sdk-v2.12.0.zip"));
        Assert.Null(StreamlineDownloadService.ParseVersionFromZipName("not-a-streamline.zip"));
        Assert.Null(StreamlineDownloadService.ParseVersionFromZipName("streamline-sdk-.zip"));
        Assert.Null(StreamlineDownloadService.ParseVersionFromZipName("streamline-sdk-2.12.0.txt"));
    }

    /// <summary>
    /// v0.0.41 root-cause guard: StreamlineSDK callers pass the bin\x64 folder itself; the
    /// old code appended bin\x64 unconditionally → ...\bin\x64\bin\x64 → every Streamline
    /// sync silently failed and dlssg/dlssd/deepdvc never updated.
    /// </summary>
    [Fact]
    public void ResolveBinPath_AcceptsRootOrBinX64_NoDoubling()
    {
        var root = Path.Combine(Path.GetTempPath(), $"slt_{Guid.NewGuid():N}");
        var binX64 = Path.Combine(root, "bin", "x64");
        Directory.CreateDirectory(binX64);
        try
        {
            File.WriteAllBytes(Path.Combine(binX64, "nvngx_dlss.dll"), new byte[] { 1 });

            // DLL folder passed directly (the real Streamline call path) — no doubling.
            Assert.Equal(binX64, UpgradeService.ResolveBinPath(binX64));
            // SDK root passed — descends into bin\x64.
            Assert.Equal(binX64, UpgradeService.ResolveBinPath(root));
            // Folder with no DLL anywhere — returned as-is (caller's File.Exists check fails it).
            var empty = Path.Combine(root, "empty");
            Directory.CreateDirectory(empty);
            Assert.Equal(empty, UpgradeService.ResolveBinPath(empty));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
