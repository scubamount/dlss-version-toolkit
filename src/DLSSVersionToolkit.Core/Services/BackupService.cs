namespace DLSSVersionToolkit.Core.Services;

using System.Diagnostics;
using DLSSVersionToolkit.Core.Models;

public interface IBackupService
{
	string? CreateBackup(string releaseFolderPath, string versionsParentPath, bool deferCleanup = false);
	bool RestoreBackup(string backupPath, string releaseFolderPath);
	string? UnrestoredFolder => null;
	string? PrepareRestoreTarget(string versionsParentPath) => BackupService.CurrentReleaseVersionFolder(versionsParentPath);
	/// <summary>Deletes backups beyond the newest <paramref name="keepCount"/>; returns how many were removed.</summary>
	int CleanupOldBackups(string versionsParentPath, int keepCount = BackupService.DefaultKeepCount);
	/// <summary>Verifies that a backup directory exists, contains files, and optionally matches expected file count.</summary>
	bool VerifyBackup(string backupPath, int expectedFileCount = -1);
}

/// <summary>One on-disk NGX backup folder, parsed from its timestamped name.</summary>
public sealed record BackupEntry(string Path, DateTime Timestamp, int FileCount);

public class BackupService : IBackupService
{
    private readonly Action<string, string> _move;
    public BackupService() : this(Directory.Move) { }
    internal BackupService(Action<string, string> move) => _move = move;
    private (string Aside, string Target)? _pendingRollback;
    public string? UnrestoredFolder => _pendingRollback?.Aside;

    // Canonical backup-folder prefix and restore-aside suffix live on NgxScanner, because the
    // SCANNER is the component that must skip these folders. Duplicating the literal here is
    // how a producer and its skip-filter drift apart (rename the prefix, the scanner silently
    // starts listing backups as installed versions).
    private const string BackupPrefix = NgxScanner.BackupFolderPrefix;

    /// <summary>
    /// Backups retained per versions parent. ONE definition: the interface default and the
    /// producer both read it. A manual restore prunes only after it has used the selected backup.
    /// </summary>
    public const int DefaultKeepCount = 10;

    /// <summary>
    /// Enumerates backup folders under a versions parent, newest first. These folders have
    /// always been created by every sync (and restored automatically on rollback) — this just
    /// makes them visible so a user can roll back manually. Unparseable names are skipped.
    /// </summary>
    public static List<BackupEntry> ListBackups(string versionsParentPath)
    {
        var result = new List<BackupEntry>();
        if (string.IsNullOrEmpty(versionsParentPath) || !Directory.Exists(versionsParentPath))
            return result;
        try
        {
            foreach (var dir in Directory.GetDirectories(versionsParentPath, $"{BackupPrefix}*", SearchOption.TopDirectoryOnly))
            {
                var stamp = System.IO.Path.GetFileName(dir).Substring(BackupPrefix.Length);
                if (DateTime.TryParseExact(stamp, ["yyyyMMdd-HHmmss", "yyyyMMdd-HHmmss-fffffff"], null,
                        System.Globalization.DateTimeStyles.None, out var ts))
                    result.Add(new BackupEntry(dir, ts, CountFiles(dir)));
            }
        }
        catch (Exception ex) { Debug.WriteLine($"ListBackups: error: {ex.Message}"); }
        return result.OrderByDescending(e => e.Timestamp).ToList();
    }
    /// <summary>
    /// Canonical NGX DLL set — derives from <see cref="UpgradeService.NgxDllNames"/> so this
    /// list can never silently diverge from what syncs (v0.0.43: DeepDVC was missing from a
    /// hardcoded sibling list for releases and never got backed up).
    /// </summary>
    private static readonly string[] DllNames = UpgradeService.NgxDllNames;

    public string? CreateBackup(string releaseFolderPath, string versionsParentPath, bool deferCleanup = false)
    {
        if (string.IsNullOrEmpty(releaseFolderPath) || string.IsNullOrEmpty(versionsParentPath))
            return null;

        if (!Directory.Exists(releaseFolderPath))
            return null;

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        bool isUnderProgramData = !string.IsNullOrEmpty(programData) &&
            OperationGuard.IsPathWithin(versionsParentPath, Path.Combine(programData, "NVIDIA"));
        bool isUnderAppData = !string.IsNullOrEmpty(appData) &&
            OperationGuard.IsPathWithin(versionsParentPath, Path.Combine(appData, "NVIDIA"));
        if (!isUnderProgramData && !isUnderAppData)
        {
            return null;
        }

        // The two SDK syncs often run in the same second. Publish only complete snapshots.
        var backupPath = Path.Combine(versionsParentPath, $"{BackupPrefix}{Guid.NewGuid():N}.partial");

        var sourceFileCount = CountFiles(releaseFolderPath);
        if (sourceFileCount == 0)
            return null;

        try
        {
            var effectiveSource = OperationGuard.EnsureLongPathSupport(releaseFolderPath);
            var effectiveDest = OperationGuard.EnsureLongPathSupport(backupPath);

            CopyDirectory(effectiveSource, effectiveDest);

            var backupFileCount = CountFiles(backupPath);
            if (backupFileCount != sourceFileCount)
            {
                try { Directory.Delete(backupPath, true); }
                catch (Exception ex_c) { Debug.WriteLine($"CreateBackup: cleanup failed ({ex_c.Message})"); }
                return null;
            }

            var snapshot = Path.Combine(versionsParentPath, $"{BackupPrefix}{DateTime.Now:yyyyMMdd-HHmmss-fffffff}");
            Directory.Move(backupPath, snapshot);
            if (!deferCleanup)
                CleanupOldBackups(versionsParentPath);
            return snapshot;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CreateBackup: error: {ex.Message}");
            try { Directory.Delete(backupPath, true); }
            catch (Exception ex_c) { Debug.WriteLine($"CreateBackup: cleanup after error failed ({ex_c.Message})"); }
            return null;
        }
    }

    public string? PrepareRestoreTarget(string versionsParentPath)
    {
        // A failed rollback hides the active version from the scanner. Finish that move
        // before taking another safety copy, never substituting an older release.
        if (_pendingRollback is not { } pending ||
            !string.Equals(Path.GetDirectoryName(pending.Target), Path.TrimEndingDirectorySeparator(versionsParentPath),
                StringComparison.OrdinalIgnoreCase))
            return CurrentReleaseVersionFolder(versionsParentPath);

        try
        {
            if (!Directory.Exists(pending.Target))
                _move(pending.Aside, pending.Target);
            _pendingRollback = null;
            return pending.Target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"PrepareRestoreTarget: {ex.Message}");
            return null;
        }
    }

    internal static string? CurrentReleaseVersionFolder(string versionsParentPath)
    {
        try
        {
            if (!Directory.Exists(versionsParentPath))
                return null;
            return NgxScanner.OrderVersionFoldersNewestFirst(
                    Directory.GetDirectories(versionsParentPath)
                        .Where(d => NgxScanner.IsVersionFolderName(Path.GetFileName(d))))
                .FirstOrDefault();
        }
        catch { return null; }
    }

    public bool RestoreBackup(string backupPath, string releaseFolderPath)
    {
        _pendingRollback = null;
        if (string.IsNullOrEmpty(backupPath) || string.IsNullOrEmpty(releaseFolderPath))
            return false;

        var expectedCount = CountFiles(backupPath);
        if (expectedCount == 0)
            return false;

        // Stage the entire restore before moving the active release. A previous interrupted
        // restore may have left the only good copy in a sibling ending in .restoring.
        var prefix = releaseFolderPath + "." + Guid.NewGuid().ToString("N");
        var staged = prefix + ".new" + NgxScanner.RestoreAsideSuffix;
        var aside = prefix + NgxScanner.RestoreAsideSuffix;
        try
        {
            CopyDirectory(OperationGuard.EnsureLongPathSupport(backupPath), OperationGuard.EnsureLongPathSupport(staged));
            if (CountFiles(staged) != expectedCount)
                return false;

            if (Directory.Exists(releaseFolderPath))
            {
                _move(releaseFolderPath, aside);
                _pendingRollback = (aside, releaseFolderPath);
            }
            try
            {
                _move(staged, releaseFolderPath);
                _pendingRollback = null;
            }
            catch
            {
                if (_pendingRollback != null)
                {
                    _move(aside, releaseFolderPath);
                    _pendingRollback = null;
                }
                throw;
            }

            DeleteTemporaryFolder(aside);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"RestoreBackup: {ex.Message}");
            return false;
        }
        finally
        {
            DeleteTemporaryFolder(staged);
        }
    }

    private static void DeleteTemporaryFolder(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception ex) { Debug.WriteLine($"RestoreBackup: could not clean up {path}: {ex.Message}"); }
    }

    public int CleanupOldBackups(string versionsParentPath, int keepCount = DefaultKeepCount)
    {
        if (string.IsNullOrEmpty(versionsParentPath) || !Directory.Exists(versionsParentPath))
            return 0;

        var removed = 0;
        try
        {
            // Route through ListBackups so retention counts EXACTLY the backups the user can
            // see. This used to glob the prefix directly, which counted unparseable names
            // (.dlss-backup-garbage) that ListBackups skips — so a stray folder silently
            // pushed a real, listed backup past keepCount and deleted it. Detector and applier
            // must answer "what is a backup" with one function or they drift.
            var backups = ListBackups(versionsParentPath)
                .Skip(keepCount)
                .ToList();

            foreach (var backup in backups)
            {
                try { Directory.Delete(backup.Path, true); removed++; }
                catch (Exception ex_b) { Debug.WriteLine($"CleanupOldBackups: delete failed: {ex_b.Message}"); }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"CleanupOldBackups: error: {ex.Message}"); }
        return removed;
    }

    private static int CountFiles(string path)
    {
        try
        {
            return Directory.GetFiles(path, "*", SearchOption.AllDirectories).Length;
        }
        catch (Exception ex) { Debug.WriteLine($"CountFiles: error: {ex.Message}"); return 0; }
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (!Directory.Exists(destination))
            Directory.CreateDirectory(destination);

        foreach (var file in Directory.GetFiles(source))
        {
            var destFile = Path.Combine(destination, Path.GetFileName(file));
            File.Copy(file, destFile, true);
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            var destDir = Path.Combine(destination, Path.GetFileName(dir));
            CopyDirectory(dir, destDir);
        }
    }
	public bool VerifyBackup(string backupPath, int expectedFileCount = -1)
	{
		return OperationGuard.VerifyBackupDirectory(backupPath, expectedFileCount);
	}
}