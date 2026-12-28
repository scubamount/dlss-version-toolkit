namespace DLSSVersionToolkit.Core.Services;

using System.Diagnostics;
using System.IO;
using DLSSVersionToolkit.Core.Models;

public interface IStreamlineScanner
{
    DLSSVersionEntry? Scan(string? streamlinePath);
    string? AutoDetectInDownloads();
}

public class StreamlineScanner : IStreamlineScanner
{
    /// <summary>
    /// NGX DLL → component map. The NGX entries derive from <see cref="UpgradeService.NgxDllNames"/>
    /// (canonical set — v0.0.43 proved hardcoded siblings silently drift); sl.common.dll is the
    /// Streamline-only extra. Static so the UI/grid and scan agree forever.
    /// </summary>
    private static readonly Dictionary<string, string> DllToComponent = GetDllToComponent();

    /// <summary>Shared by <see cref="StreamlineScanner"/> and <see cref="GlobalScanner"/> so the
    /// AnWave/global scan and the Streamline scan can never disagree about component names.</summary>
    public static Dictionary<string, string> GetDllToComponent()
    {
        var map = new Dictionary<string, string>
        {
            { "nvngx_dlss.dll", "dlss" },
            { "nvngx_dlssg.dll", "dlssg" },
            { "nvngx_dlssd.dll", "dlssd" },
            { "nvngx_deepdvc.dll", "deepdvc" },
            { "sl.common.dll", "streamline" }
        };
        // Reconcile with the canonical set: anything UpgradeService syncs must be mappable.
        foreach (var dll in UpgradeService.NgxDllNames)
            if (!map.ContainsKey(dll))
                map[dll] = dll.Replace("nvngx_", "").Replace(".dll", "");
        return map;
    }

    public DLSSVersionEntry? Scan(string? streamlinePath)
    {
        if (string.IsNullOrEmpty(streamlinePath))
            return null;

        var binPath = Path.Combine(streamlinePath, "bin", "x64");
        return ScanFolder(Directory.Exists(binPath) ? binPath : streamlinePath, isSdk: true);
    }

    internal static DLSSVersionEntry? ScanFolder(string binPath, bool isSdk)
    {
        if (!Directory.Exists(binPath) || IsReparsePoint(binPath))
            return null;

        var entry = new DLSSVersionEntry
        {
            Source = isSdk ? "StreamlineSDK" : "AnWave",
            BuildID = "unknown",
            DLSS = NgxConfigParser.VersionAbsent,
            FrameGen = NgxConfigParser.VersionAbsent,
            DLSSD = NgxConfigParser.VersionAbsent,
            DeepDVC = NgxConfigParser.VersionAbsent,
            DLSSNR = NgxConfigParser.VersionAbsent,
            Streamline = isSdk ? NgxConfigParser.VersionAbsent : "N/A",
            Path = binPath
        };

        bool foundAny = false;

        foreach (var kvp in DllToComponent)
        {
            if (!isSdk && kvp.Value == "streamline")
                continue;
            var fullPath = Path.Combine(binPath, kvp.Key);
            if (File.Exists(fullPath) && !IsReparsePoint(fullPath))
            {
                foundAny = true;
                var version = GetDllVersion(fullPath);

                switch (kvp.Value)
                {
                    case "dlss":
                        entry.DLSS = version;
                        entry.BuildID = version != "Unknown" ? version : entry.BuildID;
                        break;
                    case "dlssg":
                        entry.FrameGen = version;
                        break;
                    case "dlssd":
                        entry.DLSSD = version;
                        break;
                    case "deepdvc":
                        entry.DeepDVC = version;
                        break;
                    case "dlssnr":
                        entry.DLSSNR = version;
                        break;
                    case "streamline":
                        entry.Streamline = version;
                        break;
                }
            }
        }

        return foundAny ? entry : null;
    }

    public string? AutoDetectInDownloads()
    {
        var downloads = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloadsPath = Path.Combine(downloads, "Downloads");

        if (!Directory.Exists(downloadsPath))
            return null;

        try
        {
            // v0.0.40: order by parsed version DESC — first-match used to return whichever
            // old manual extract happened to enumerate first (e.g. 2.11.1 shadowing 2.12.0).
            var candidates = Directory.GetDirectories(downloadsPath)
                .Where(d => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(d), "streamline-sdk", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .OrderByDescending(d =>
                {
                    var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(d), @"(\d+(?:\.\d+)+)");
                    return m.Success && Version.TryParse(m.Groups[1].Value, out var v) ? v : new Version(0, 0);
                })
                .ToList();

            foreach (var candidate in candidates)
            {
                var binPath = Path.Combine(candidate, "bin", "x64");
                if (Directory.Exists(binPath) && DllToComponent.Keys.Any(dll => File.Exists(Path.Combine(binPath, dll))))
                    return candidate;
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Reads a DLL's version through <see cref="DllVersionReader"/> (the single source of truth
    /// for "what version is this DLL", including comma-form normalization) and rejects anything
    /// that isn't a plausible version string. Returns "Unknown" when unreadable.
    /// </summary>
    private static string GetDllVersion(string dllPath)
    {
        var version = DllVersionReader.ReadFileVersion(dllPath);
        // One validity rule for the whole tree (v0.0.61): DllVersionReader.IsValidVersion.
        return DllVersionReader.IsValidVersion(version) ? version! : "Unknown";
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attr = File.GetAttributes(path);
            return attr.HasFlag(FileAttributes.ReparsePoint);
        }
        catch { return false; }
    }
}