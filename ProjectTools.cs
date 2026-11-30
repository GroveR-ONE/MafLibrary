using System.Diagnostics;
using System.IO.Compression;
using System.Text;

static class ProjectTools
{
    public static async Task<(int ExitCode, string Output)> RunAsync(string executable, string workingDirectory, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = workingDirectory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.StandardOutputEncoding = Encoding.UTF8;
        start.StandardErrorEncoding = Encoding.UTF8;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException($"Не удалось запустить {Path.GetFileName(executable)}.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try { await process.WaitForExitAsync(timeoutCts.Token); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch { } throw; }
        var output = (await stdout) + (await stderr);
        if (output.Length > 100_000) output = output[..100_000] + "\n… вывод сокращён";
        return (process.ExitCode, output.Trim());
    }

    public static string? FindGit()
    {
        var candidates = new[] { "C:\\Program Files\\Git\\cmd\\git.exe", "C:\\Program Files\\Git\\bin\\git.exe" };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static async Task<(string Path, long Size)> CreateArchiveAsync(string projectRoot, string backupRoot, CancellationToken cancellationToken)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        Directory.CreateDirectory(backupRoot);
        var archivePath = Path.Combine(backupRoot, $"MafLibrary-project-{stamp}-{Guid.NewGuid():N}"[..("MafLibrary-project-".Length + stamp.Length + 7)] + ".zip");
        var temp = archivePath + ".tmp";
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj", "data", "backups", ".restore", ".staging", "tools/history" };
        try
        {
            using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(projectRoot, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(projectRoot, file);
                    var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (parts.Any(part => excluded.Contains(part)) || relative.Replace('\\', '/').StartsWith("tools/history/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (Path.GetFileName(file).Equals("MafLibrary.exe", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(file).Equals(".user", StringComparison.OrdinalIgnoreCase)) continue;
                    archive.CreateEntryFromFile(file, relative.Replace('\\', '/'), CompressionLevel.Fastest);
                }
            }
            File.Move(temp, archivePath);
            return (archivePath, new FileInfo(archivePath).Length);
        }
        catch { try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } throw; }
    }
}
