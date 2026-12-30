namespace DLSSVersionToolkit.Core.Services;

internal static class AtomicFile
{
    public static void WriteAllText(string path, string contents)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, leaveOpen: true))
                    writer.Write(contents);
                stream.Flush(flushToDisk: true);
            }
            Publish(temp, path);
        }
        finally { DeleteTemporary(temp); }
    }

    public static async Task WriteAllTextAsync(string path, string contents, CancellationToken ct)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                await using (var writer = new StreamWriter(stream, leaveOpen: true))
                    await writer.WriteAsync(contents.AsMemory(), ct);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            Publish(temp, path);
        }
        finally { DeleteTemporary(temp); }
    }

    private static void Publish(string temp, string path)
    {
        if (File.Exists(path))
        {
            // On Windows, File.Move cannot overwrite a file that is open anywhere. File.Replace can when
            // the readers share delete access, and it keeps the old file's permissions.
            try
            {
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            // It can also fail after it removed the old file. The new one is complete, so move it into place.
            catch (IOException) when (!File.Exists(path)) { }
        }
        File.Move(temp, path);
    }

    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not remove {path}: {ex.Message}");
        }
    }
}
