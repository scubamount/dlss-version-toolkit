namespace DLSSVersionToolkit.Core.Services;

using DLSSVersionToolkit.Core.Models;
using System.Diagnostics;

public interface IUpgradeService
{
    UpgradeOperation UpgradeFromStaging(string ngxBasePath);
    UpgradeOperation SyncToNGX(string sourcePath, string sourceType, string ngxBasePath);
    UpgradeOperation SyncFromDlssSDK(string zipPath, string ngxBasePath);
}

public class UpgradeService : IUpgradeService
{
    private readonly INgxScanner _ngxScanner;
    private readonly IBackupService _backupService;
    // Canonical, shared with the scanner. Was a private duplicate of the same literal — if
    // NVIDIA ever moves this subpath, one copy would be updated and the other would silently
    // back up / sync the wrong directory.
    private static readonly string ReleaseSubPath = NgxScanner.ReleaseSubPath;
    
    // Public so tests can assert coverage: v0.0.43 audit found nvngx_deepdvc.dll missing
    // here, so DeepDVC was never synced and stayed stale forever while the other three updated.
    public static readonly string[] NgxDllNames = { "nvngx_dlss.dll", "nvngx_dlssg.dll", "nvngx_dlssd.dll", "nvngx_deepdvc.dll", "nvngx_dlssnr.dll" };

    public UpgradeService(INgxScanner ngxScanner, IBackupService backupService, IVersionComparer versionComparer)
    {
        _ngxScanner = ngxScanner;
        _backupService = backupService;
        _versionComparer = versionComparer;
    }

    // v0.0.57: "is X newer than Y" has ONE definition (IVersionComparer, padded 4-part compare).
    // A private re-implementation lived here that lacked VersionComparer's pad-to-4 fix, so
    // 2-part versions ("310.6") crashed it into its catch -> "never newer" HERE while the same
    // input compared correctly everywhere else. Detector and applier must share one function.
    private readonly IVersionComparer _versionComparer;

    public UpgradeOperation UpgradeFromStaging(string ngxBasePath)
    {
        // Auto-detect via the shared write-root rule, not a local ProgramData literal.
        if (string.IsNullOrEmpty(ngxBasePath))
            ngxBasePath = NgxPathResolver.GetWritableBase(null) ?? "";

        if (!IsPathAllowed(ngxBasePath))
        {
            return new UpgradeOperation
            {
                Status = OperationStatus.Failed,
                ErrorMessage = "Path not in allowed list."
            };
        }

        var operation = new UpgradeOperation
        {
            SourceType = "Staging",
            TargetType = "NGX_Release"
        };

        var releases = _ngxScanner.Scan(ngxBasePath).Where(e => e.Source == "NGX_Release").ToList();
        var stagings = _ngxScanner.Scan(ngxBasePath).Where(e => e.Source == "NGX_Staging").ToList();

        if (releases.Count == 0)
        {
            operation.Status = OperationStatus.Failed;
            operation.ErrorMessage = "No Release version found";
            return operation;
        }

        if (stagings.Count == 0)
        {
            operation.Status = OperationStatus.Failed;
            operation.ErrorMessage = "No staging versions available for upgrade";
            return operation;
        }

        var latestRelease = releases.OrderByDescending(e => VersionComparer.ParseLoose(e.DLSS) ?? new Version(0, 0)).First();
        var latestStaging = stagings.OrderByDescending(e => VersionComparer.ParseLoose(e.DLSS) ?? new Version(0, 0)).First();

        if (!_versionComparer.IsNewer(latestStaging.DLSS, latestRelease.DLSS))
        {
            operation.Status = OperationStatus.Completed;
            operation.ErrorMessage = $"Release is already up to date ({latestRelease.DLSS} >= {latestStaging.DLSS})";
            return operation;
        }

        operation.SourcePath = latestStaging.Path;
        operation.TargetPath = latestRelease.Path;

        return PerformUpgrade(operation, ngxBasePath, latestStaging);
    }

    public UpgradeOperation SyncToNGX(string sourcePath, string sourceType, string ngxBasePath)
    {
        // Collect NGX candidate paths, the WRITE root first (v0.76) — the same order the scan uses
        // for its NGX Release row (ScanService.OrderForRowScan). Before, a read-only registry root
        // listed first could win here, so the sync targeted one tree and the grid showed another.
        var candidates = ScanService.OrderForRowScan(
            GetNgxCandidatePaths(ngxBasePath), NgxPathResolver.GetWritableBase(ngxBasePath));

        // Find NGX Release across all candidate paths (similar to ScanService.ScanAllAsync)
        var ngxScanner = new NgxScanner(new NgxConfigParser());
        List<DLSSVersionEntry>? releases = null;
        string? foundPath = null;

        foreach (var candidate in candidates)
        {
            try
            {
                var found = ngxScanner.Scan(candidate).Where(e => e.Source == "NGX_Release").ToList();
                if (found.Count > 0)
                {
                    releases = found;
                    foundPath = candidate;
                    break;
                }
            }
            catch (UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"SyncToNGX: access denied scanning NGX path: {candidate}");
            }
        }

        if (releases == null || releases.Count == 0)
        {
            return new UpgradeOperation
            {
                Status = OperationStatus.Failed,
                ErrorMessage = "No Release version found"
            };
        }

        if (!IsPathAllowed(foundPath!))
        {
            return new UpgradeOperation
            {
                Status = OperationStatus.Failed,
                ErrorMessage = "Target NGX path not in allowed list."
            };
        }

        var operation = new UpgradeOperation
        {
            SourceType = sourceType,
            TargetType = "NGX_Release",
            SourcePath = sourcePath,
            TargetPath = releases.OrderByDescending(e => VersionComparer.ParseLoose(e.DLSS) ?? new Version(0, 0)).First().Path
        };

        var sourceVersions = ReadSourceVersions(sourcePath, sourceType);
        if (sourceVersions == null)
        {
            operation.Status = OperationStatus.Failed;
            operation.ErrorMessage = "Required DLLs not found in source path";
            return operation;
        }

	var latestRelease = releases.OrderByDescending(e => VersionComparer.ParseLoose(e.DLSS) ?? new Version(0, 0)).First();

	if (!_versionComparer.IsNewer(sourceVersions.DLSS, latestRelease.DLSS))
	{
// Same version — but still sync if the SOURCE provides any DLL the target lacks (incomplete
// install). The guard used to check only nvngx_dlss.dll while PerformSync writes all of
// NgxDllNames, so a missing dlssg/dlssd/deepdvc never triggered recreation (v0.0.57). v0.64:
// intersect with source presence — v0.63 grew the set with nvngx_dlssnr.dll, which no source
// ships yet, so an unfulfillable "missing" kept every up-to-date install re-syncing forever.
var needsResync = ShouldResyncForMissingDlls(operation.TargetPath, operation.SourcePath);
		if (!needsResync)
		{
			operation.Status = OperationStatus.Completed;
			operation.ErrorMessage = "Source is not newer than NGX Release";
			return operation;
		}
		// DLL(s) the source can provide are missing — fall through to PerformSync to recreate them.
	}

        return PerformSync(operation, foundPath!, sourceVersions);
    }

    public UpgradeOperation SyncFromDlssSDK(string zipPath, string ngxBasePath)
    {
        // Auto-detect via the shared write-root rule, not a local ProgramData literal.
        if (string.IsNullOrEmpty(ngxBasePath))
            ngxBasePath = NgxPathResolver.GetWritableBase(null) ?? "";

        if (!File.Exists(zipPath))
        {
            return new UpgradeOperation
            {
                Status = OperationStatus.Failed,
                ErrorMessage = $"DLSS SDK zip not found: {zipPath}"
            };
        }

        if (!IsPathAllowed(ngxBasePath))
        {
            return new UpgradeOperation
            {
                Status = OperationStatus.Failed,
                ErrorMessage = "Target NGX path not in allowed list."
            };
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"DLSSVersionToolkit_DlssSDK_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, tempDir);

            // Look for DLLs in DLSS/bin/Win64/ first, then fall back to any nvngx_*.dll
            string? binPath = FindDllFolder(tempDir);
            if (binPath == null)
            {
                return new UpgradeOperation
                {
                    Status = OperationStatus.Failed,
                    ErrorMessage = "Could not find nvngx DLLs inside the downloaded SDK zip."
                };
            }

            return SyncToNGX(binPath, "DlssSDK", ngxBasePath);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
            catch (Exception ex) { Debug.WriteLine($"SyncFromDlssSDK: temp dir cleanup failed: {ex.Message}"); }
        }
    }

    private static List<string> GetNgxCandidatePaths(string? ngxBasePath)
    {
        // Delegates to the shared resolver (v0.0.38): explicit → driver registry → defaults.
        return NgxPathResolver.GetCandidatePaths(ngxBasePath);
    }

    private static string? FindDllFolder(string rootDir)
    {
        // Known layouts, newest first:
        //   - NVIDIA/DLSS demo zip (v310.7.0): DLSS_Sample_App/bin/ngx_dlss_demo/nvngx_dlss.dll
        //   - older demo zips:                 DLSS/bin/Win64/nvngx_dlss.dll
        //   - NVIDIA-RTX/Streamline SDK:        bin/x64/nvngx_dlss.dll (handled by StreamlineDownloadService)
        // Verified against the actual v310.7.0 artifact — the demo zip ships ONLY nvngx_dlss.dll
        // (no dlssg/dlssd) under DLSS_Sample_App/bin/ngx_dlss_demo/.
        var knownRelative = new[]
        {
            Path.Combine("DLSS_Sample_App", "bin", "ngx_dlss_demo"),
            Path.Combine("DLSS", "bin", "Win64"),
            Path.Combine("bin", "x64"),
        };
        foreach (var rel in knownRelative)
        {
            var candidate = Path.Combine(rootDir, rel);
            if (OperationGuard.VerifyDllSignature(Path.Combine(candidate, "nvngx_dlss.dll")))
                return candidate;
        }

        // Fall back: find any nvngx_dlss.dll anywhere in the extracted folder
        var found = Directory.EnumerateFiles(rootDir, "nvngx_dlss.dll", SearchOption.AllDirectories)
            .FirstOrDefault(OperationGuard.VerifyDllSignature);
        if (found != null) return Path.GetDirectoryName(found);

        return null;
    }

    private UpgradeOperation PerformUpgrade(UpgradeOperation operation, string ngxBasePath, DLSSVersionEntry staging)
    {
        operation.Status = OperationStatus.InProgress;
        var releaseVersionsPath = Path.Combine(ngxBasePath, ReleaseSubPath);

	var backupPath = _backupService.CreateBackup(operation.TargetPath, releaseVersionsPath);
	if (backupPath == null)
	{
		operation.Status = OperationStatus.Failed;
		operation.ErrorMessage = "Failed to create backup";
		return operation;
	}

	// Verify backup was created successfully
	if (!_backupService.VerifyBackup(backupPath))
	{
		operation.Status = OperationStatus.Failed;
		operation.ErrorMessage = "Backup verification failed — backup directory is empty or invalid.";
		return operation;
	}

        operation.BackupPath = backupPath;
        var changes = new List<(string Destination, bool Existed)>();
        try
        {
		foreach (var dll in NgxDllNames)
		{
			var srcDll = FindDll(staging.Path, dll);
			if (srcDll == null) continue;

			var destDll = FindDll(operation.TargetPath, dll)
				?? Path.Combine(operation.TargetPath, dll);

			if (!OperationGuard.VerifyDllSignature(srcDll))
			{
				throw new InvalidOperationException($"DLL {dll} failed signature verification");
			}
            ReplaceFile(srcDll, destDll, changes);
            operation.FilesCopied.Add(dll);
		}

		var srcConfig = FindConfig(staging.Path);
		var destConfig = FindConfig(operation.TargetPath)
			?? Path.Combine(operation.TargetPath, "nvngx_package_config.txt");
		if (srcConfig != null)
		{
            ReplaceFile(srcConfig, destConfig, changes);
			operation.FilesCopied.Add("nvngx_package_config.txt");
		}

            if (!VerifyCopiedFiles(staging.Path, operation.TargetPath))
            {
                throw new InvalidOperationException("Post-copy verification failed");
            }

            operation.Status = OperationStatus.Completed;
            operation.CompletedAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            operation.Status = OperationStatus.Failed;
            operation.ErrorMessage = ex.Message;

            RollBackChanges(operation, changes);
        }

        return operation;
    }

    private UpgradeOperation PerformSync(UpgradeOperation operation, string ngxBasePath, DLSSVersionEntry source)
    {
        operation.Status = OperationStatus.InProgress;
        var releaseVersionsPath = Path.Combine(ngxBasePath, ReleaseSubPath);

	var backupPath = _backupService.CreateBackup(operation.TargetPath, releaseVersionsPath);
	if (backupPath == null)
	{
		operation.Status = OperationStatus.Failed;
		operation.ErrorMessage = "Failed to create backup";
		return operation;
	}

	// Verify backup was created successfully
	if (!_backupService.VerifyBackup(backupPath))
	{
		operation.Status = OperationStatus.Failed;
		operation.ErrorMessage = "Backup verification failed — backup directory is empty or invalid.";
		return operation;
	}

        operation.BackupPath = backupPath;
        var changes = new List<(string Destination, bool Existed)>();
        try
        {
            var binPath = ResolveBinPath(operation.SourcePath);

			foreach (var dll in NgxDllNames)
			{
				var srcDll = Path.Combine(binPath, dll);
				if (!File.Exists(srcDll)) continue;

				var destDll = FindDll(operation.TargetPath, dll)
					?? Path.Combine(operation.TargetPath, dll);

				if (!OperationGuard.VerifyDllSignature(srcDll))
				{
					throw new InvalidOperationException($"DLL {dll} failed signature verification");
				}
				// A missing companion can trigger a repair from an older SDK. Keep newer DLLs.
				if (File.Exists(destDll) && _versionComparer.IsNewer(
					DllVersionReader.ReadFileVersion(destDll) ?? "", DllVersionReader.ReadFileVersion(srcDll) ?? ""))
					continue;
                ReplaceFile(srcDll, destDll, changes);
                operation.FilesCopied.Add(dll);
			}

		var srcConfig = Path.Combine(binPath, "nvngx_package_config.txt");
		var destConfig = FindConfig(operation.TargetPath)
			?? Path.Combine(operation.TargetPath, "nvngx_package_config.txt");
		if (operation.FilesCopied.Contains("nvngx_dlss.dll") && File.Exists(srcConfig))
		{
            ReplaceFile(srcConfig, destConfig, changes);
			operation.FilesCopied.Add("nvngx_package_config.txt");
		}

            if (!VerifyCopiedFiles(binPath, operation.TargetPath, operation.FilesCopied))
            {
                throw new InvalidOperationException("Post-copy verification failed");
            }

            // Streamline plugin override (v0.67): once the nvngx set has landed and verified,
            // mirror every Streamline plugin DLL the source carries into its plugin model tree
            // — the tree the driver's streamline override reads (RE from glom; see
            // NgxModelLayout). Sources without sl.* DLLs (the DLSS demo zip) no-op. Sync is
            // idempotent by construction (same packed folder => byte-identical payload), so no
            // per-plugin backup. Activation comes from WriteNgXConfig's per-plugin sections.
            var pl = StreamlineOverrideService.SyncPlugins(binPath, ngxBasePath);
            foreach (var w in pl.Written) operation.FilesCopied.Add("plugins\\" + w);
            foreach (var s in pl.Skipped)
                Debug.WriteLine($"PerformSync: streamline plugin {s}");

            operation.Status = OperationStatus.Completed;
            operation.CompletedAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            operation.Status = OperationStatus.Failed;
            operation.ErrorMessage = ex.Message;

            RollBackChanges(operation, changes);
        }

        return operation;
    }

    private static void ReplaceFile(string source, string destination, List<(string Destination, bool Existed)> changes)
    {
        var existed = File.Exists(destination);
        OperationGuard.CopyVerified(source, destination);
        changes.Add((destination, existed));
    }

    private void RollBackChanges(UpgradeOperation operation, List<(string Destination, bool Existed)> changes)
    {
        if (changes.Count == 0) return;
        if (_backupService.RestoreBackup(operation.BackupPath, operation.TargetPath))
        {
            operation.Status = OperationStatus.RolledBack;
            return;
        }

        // A reader holding a different DLL can prevent renaming the whole release folder on
        // Windows. Undo just the files we replaced, without touching the locked companion.
        var restored = Directory.Exists(operation.TargetPath);
        if (restored)
        {
            foreach (var (destination, existed) in changes)
            {
                try
                {
                    if (existed)
                    {
                        var relative = Path.GetRelativePath(operation.TargetPath, destination);
                        OperationGuard.CopyVerified(Path.Combine(operation.BackupPath, relative), destination);
                    }
                    else File.Delete(destination);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    restored = false;
                    Debug.WriteLine($"Could not roll back {destination}: {ex.Message}");
                }
            }
        }
        if (restored)
            operation.Status = OperationStatus.RolledBack;
        else
            operation.ErrorMessage += $" Restore failed. Close running games and restore {operation.BackupPath} from NGX Backups.";
    }

    // One allowlist for the whole app: NgxPathResolver.WriteRoots. This used to be a private
    // rebuild of the same two literals — a second copy of the same rule is a second thing to keep
    // in sync, and the import path proved it by writing somewhere neither copy allowed.
    private static bool IsPathAllowed(string path) =>
        NgxPathResolver.IsWritableRoot(path);

    private static bool VerifyCopiedFiles(string srcFolder, string destFolder, IEnumerable<string>? copied = null)
    {
        foreach (var dll in copied ?? NgxDllNames)
        {
            var srcDll = FindDll(srcFolder, dll);
            var destDll = FindDll(destFolder, dll);
            if (srcDll != null && (destDll == null || !OperationGuard.VerifyFile(destDll, new FileInfo(srcDll).Length)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Resolves the folder that actually contains nvngx_dlss.dll. Accepts either the SDK
    /// root or the bin\x64 folder itself (v0.0.41: callers pass bin\x64 directly, and the
    /// old unconditional Path.Combine(sourcePath, "bin", "x64") for StreamlineSDK produced
    /// ...\bin\x64\bin\x64 — so every Streamline sync failed silently with "Required DLLs
    /// not found" and dlssg/dlssd/deepdvc were never updated).
    /// </summary>
    public static string ResolveBinPath(string sourcePath)
    {
        if (File.Exists(Path.Combine(sourcePath, "nvngx_dlss.dll"))) return sourcePath;
        var sub = Path.Combine(sourcePath, "bin", "x64");
        return File.Exists(Path.Combine(sub, "nvngx_dlss.dll")) ? sub : sourcePath;
    }

    private static DLSSVersionEntry? ReadSourceVersions(string sourcePath, string sourceType)
    {
        var binPath = ResolveBinPath(sourcePath);

        var mainDll = Path.Combine(binPath, "nvngx_dlss.dll");
        if (!File.Exists(mainDll))
            return null;

        // DllVersionReader is the single source of truth for DLL version bytes (and the only
        // place that normalizes comma-form version resources).
        var version = DllVersionReader.ReadFileVersion(mainDll) ?? "Unknown";

        return new DLSSVersionEntry
        {
            Source = sourceType,
            BuildID = version,
            DLSS = version,
            Path = sourcePath
        };
    }

    /// <summary>
    /// Which of the canonical NGX DLLs are absent from <paramref name="targetPath"/>. Public so
    /// the tests assembly can pin it: the same-version resync guard must ask this about ALL four
    /// NgxDllNames, not just nvngx_dlss.dll (v0.0.55-and-earlier hole).
    /// </summary>
    public static List<string> MissingNgxDllNames(string targetPath) =>
        NgxDllNames.Where(n => FindDll(targetPath, n) == null).ToList();

    /// <summary>
    /// Same-version resync decision (v0.0.57 guard, fixed v0.64): recreate a target DLL only when
    /// the SOURCE HAS it (the exact predicate PerformSync's copy loop uses — File.Exists under
    /// ResolveBinPath) but the target lacks it. The v0.63 bug: the canonical set grew to include
    /// nvngx_dlssnr.dll while no download source ships it, so every up-to-date install read
    /// "dlssnr missing" forever — the skip guard never fired and Update All re-synced and created
    /// a fresh backup on every run (CleanupOldBackups had no callers until v0.66 wired it into
    /// the producer). An unfulfillable
    /// "missing" must not force eternal resync; a DLL the source cannot improve is not missing.
    /// </summary>
    public static bool ShouldResyncForMissingDlls(string targetPath, string sourcePath)
    {
        var srcBin = ResolveBinPath(sourcePath);
        return NgxDllNames.Any(n =>
            File.Exists(Path.Combine(srcBin, n)) && FindDll(targetPath, n) == null);
    }

    private static string? FindDll(string folder, string dllName) =>
        DllVersionReader.FindComponentFile(folder, dllName);

    private static string? FindConfig(string folder)
    {
        try
        {
            return Directory.GetFiles(folder, "nvngx_package_config.txt", SearchOption.TopDirectoryOnly).FirstOrDefault();
        }
        catch { return null; }
    }
}