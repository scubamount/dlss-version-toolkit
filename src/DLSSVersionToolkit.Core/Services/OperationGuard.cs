namespace DLSSVersionToolkit.Core.Services;

using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;

/// <summary>
/// Shared pre-flight and verification helpers for file operations, network, and disk checks.
/// </summary>
public static class OperationGuard
{
    /// <summary>
    /// Checks if the system has network connectivity by attempting a TCP connection
    /// to GitHub's API endpoint (api.github.com:443). Returns true if reachable.
    /// </summary>
    public static bool IsNetworkAvailable(int timeoutMs = 3000)
    {
        try
        {
            // Fast check: is any network interface up?
            if (!NetworkInterface.GetIsNetworkAvailable())
                return false;

            // Verify actual connectivity by attempting TCP connect to GitHub API
            using var client = new TcpClient();
            var result = client.BeginConnect("api.github.com", 443, null, null);
            var success = result.AsyncWaitHandle.WaitOne(timeoutMs);
            if (!success)
                return false;

            client.EndConnect(result);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"IsNetworkAvailable: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Checks if the specified directory exists and is writable by attempting
    /// to create and delete a temporary file.
    /// </summary>
    public static bool IsDirectoryWritable(string directoryPath)
    {
        if (string.IsNullOrEmpty(directoryPath))
            return false;

        if (!Directory.Exists(directoryPath))
            return false;

        try
        {
            var testFile = Path.Combine(directoryPath, $"_dlssvt_write_test_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(testFile, "test");
            File.Delete(testFile);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"IsDirectoryWritable: {directoryPath} — {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Returns true when <paramref name="candidatePath"/> is <paramref name="rootPath"/>
    /// or a descendant of it. Normalized, separator-aware comparison prevents lookalike
    /// siblings such as <c>NGX-evil</c> from matching an <c>NGX</c> allowlist entry.
    /// </summary>
    public static bool IsPathWithin(string candidatePath, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(rootPath))
            return false;

        try
        {
            var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));

            return string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"IsPathWithin: {candidatePath} / {rootPath} — {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Checks if the specified directory has at least <paramref name="requiredBytes"/> free space.
    /// If the directory doesn't exist, walks up to the nearest existing parent.
    /// </summary>
    public static bool HasDiskSpace(string directoryPath, long requiredBytes)
    {
        try
        {
            // Find the nearest existing ancestor to check drive space
            var checkPath = directoryPath;
            while (!string.IsNullOrEmpty(checkPath) && !Directory.Exists(checkPath))
            {
                checkPath = Path.GetDirectoryName(checkPath);
            }

            if (string.IsNullOrEmpty(checkPath))
                return false;

            var drive = new DriveInfo(checkPath);
            if (!drive.IsReady)
                return false;

            return drive.AvailableFreeSpace >= requiredBytes;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"HasDiskSpace: {directoryPath} — {ex.Message}");
            return false;
        }
    }

    /// <summary>IMAGE_FILE_MACHINE_AMD64 — the only architecture this app installs.</summary>
    public const ushort MachineAmd64 = 0x8664;

    /// <summary>
    /// COFF Machine field of an in-memory PE image, or null when the bytes are not a PE.
    /// </summary>
    public static ushort? ReadPeMachine(byte[] data)
    {
        if (data.Length < 64 || data[0] != 'M' || data[1] != 'Z') return null;
        var peOffset = BitConverter.ToInt32(data, 0x3C);
        if (peOffset < 64 || peOffset > data.Length - 6) return null;
        if (data[peOffset] != 'P' || data[peOffset + 1] != 'E' || data[peOffset + 2] != 0 || data[peOffset + 3] != 0)
            return null;
        return BitConverter.ToUInt16(data, peOffset + 4);
    }

    internal static bool HasX64MainDll(string zipPath, bool streamline)
    {
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                if (entry.Length < 1024 || !entry.FullName.EndsWith("nvngx_dlss.dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                var parts = entry.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (!parts[^1].Equals("nvngx_dlss.dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (streamline && (parts.Length is < 3 or > 4 ||
                    !parts[^2].Equals("x64", StringComparison.OrdinalIgnoreCase) ||
                    !parts[^3].Equals("bin", StringComparison.OrdinalIgnoreCase)))
                    continue;

                using var stream = entry.Open();
                var header = new byte[Math.Min(entry.Length, 4096)];
                stream.ReadExactly(header);
                if (ReadPeMachine(header) == MachineAmd64)
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Unreadable SDK archive {zipPath}: {ex.Message}");
        }
        return false;
    }

    internal static string EnsureLongPathSupport(string path)
    {
        if (!OperatingSystem.IsWindows() || path.Length < 240 || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    internal static void CopyVerified(string source, string destination)
    {
        var staged = destination + $".{Guid.NewGuid():N}.partial";
        try
        {
            var size = new FileInfo(source).Length;
            File.Copy(source, staged);
            if (!VerifyFile(staged, size))
                throw new IOException($"Incomplete copy of {source}.");
            File.Move(staged, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
    }

    /// <summary>
    /// Verifies that a file at <paramref name="filePath"/> is an x64 PE image: minimum 1024 bytes,
    /// <c>MZ</c> at offset 0, <c>PE\0\0</c> at the DOS-header offset, and COFF Machine =
    /// AMD64 (v0.76). The machine check exists because the ARM64 Streamline SDK carries DLLs with
    /// the same names and the same version strings; only the header tells them apart.
    /// </summary>
    public static bool VerifyDllSignature(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length < 1024)
                return false;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var dosHeader = new byte[64];
            fs.ReadExactly(dosHeader);
            if (dosHeader[0] != 'M' || dosHeader[1] != 'Z')
                return false;

            var peOffset = BitConverter.ToInt32(dosHeader, 0x3C);
            if (peOffset < dosHeader.Length || peOffset > fs.Length - 4)
                return false;

            if (peOffset > fs.Length - 6)
                return false;

            fs.Position = peOffset;
            var peHeader = new byte[6];
            fs.ReadExactly(peHeader);
            return peHeader[0] == 'P' && peHeader[1] == 'E' &&
                peHeader[2] == 0 && peHeader[3] == 0 &&
                BitConverter.ToUInt16(peHeader, 4) == MachineAmd64;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"VerifyDllSignature: {filePath} — {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Verifies that a file exists at <paramref name="filePath"/> and has exactly
    /// <paramref name="expectedSize"/> bytes. If expectedSize is -1, only checks existence.
    /// </summary>
    public static bool VerifyFile(string filePath, long expectedSize = -1)
    {
        try
        {
            if (!File.Exists(filePath))
                return false;

            if (expectedSize < 0)
                return true;

            var actualSize = new FileInfo(filePath).Length;
            return actualSize == expectedSize;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"VerifyFile: {filePath} — {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Verifies that a backup directory exists, contains at least one file,
    /// and optionally matches an expected file count.
    /// </summary>
    public static bool VerifyBackupDirectory(string backupPath, int expectedFileCount = -1)
    {
        try
        {
            if (string.IsNullOrEmpty(backupPath) || !Directory.Exists(backupPath))
                return false;

            var fileCount = Directory.GetFiles(backupPath, "*", SearchOption.AllDirectories).Length;
            if (fileCount == 0)
                return false;

            if (expectedFileCount >= 0 && fileCount != expectedFileCount)
                return false;

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"VerifyBackupDirectory: {backupPath} — {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Ensures a directory exists, creating it if necessary. Returns false if creation fails.
    /// </summary>
    public static bool EnsureDirectoryExists(string directoryPath)
    {
        try
        {
            if (string.IsNullOrEmpty(directoryPath))
                return false;

            if (!Directory.Exists(directoryPath))
                Directory.CreateDirectory(directoryPath);

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EnsureDirectoryExists: {directoryPath} — {ex.Message}");
            return false;
        }
    }
}
