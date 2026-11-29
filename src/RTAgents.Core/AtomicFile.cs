using System.Text;

namespace RTAgents.Core;

/// <summary>
/// Files that are rewritten while others read them (context.json, report.md, dvh.json are polled by the dashboards
/// while the workflow checkpoints). Writers replace the file with an atomic rename, so readers see either the old or
/// the new content — never a partial file, and never a file locked mid-write.
/// </summary>
public static class AtomicFile
{
    private const int Attempts = 10;

    public static async Task WriteAllTextAsync(string path, string content, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(tmp, content, Encoding.UTF8, ct);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try { File.Move(tmp, full, overwrite: true); return; }
                // Windows refuses to replace a file another process has open without delete-sharing; wait for the reader.
                catch (IOException) when (attempt < Attempts) { await Task.Delay(20 * attempt, ct); }
                catch (UnauthorizedAccessException) when (attempt < Attempts) { await Task.Delay(20 * attempt, ct); }
            }
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>Reads while allowing a concurrent atomic replace; retries briefly if the file is momentarily unavailable.</summary>
    public static async Task<string> ReadAllTextAsync(string path, CancellationToken ct = default)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096, useAsync: true);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                return await reader.ReadToEndAsync(ct);
            }
            catch (IOException) when (attempt < Attempts && File.Exists(path)) { await Task.Delay(20 * attempt, ct); }
        }
    }
}
