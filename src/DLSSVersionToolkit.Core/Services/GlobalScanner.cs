namespace DLSSVersionToolkit.Core.Services;

using DLSSVersionToolkit.Core.Models;

public interface IGlobalScanner
{
    DLSSVersionEntry? Scan(string globalPath);
}

public class GlobalScanner : IGlobalScanner
{
    public DLSSVersionEntry? Scan(string globalPath) =>
        StreamlineScanner.ScanFolder(globalPath, isSdk: false);
}