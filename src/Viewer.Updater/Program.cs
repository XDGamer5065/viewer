using System;
using System.Diagnostics;
using System.IO;

if (args.Length != 5 || args[0] != "--apply")
{
    Console.Error.WriteLine("Usage: Viewer.Updater.exe --apply <viewer-pid> <staged-exe> <target-exe> <install-directory>");
    return 2;
}

if (!int.TryParse(args[1], out var processId))
{
    Console.Error.WriteLine("Invalid Viewer process ID.");
    return 2;
}

var stagedPath = Path.GetFullPath(args[2]);
var targetPath = Path.GetFullPath(args[3]);
var installDirectory = Path.GetFullPath(args[4]);

if (!string.Equals(Path.GetDirectoryName(targetPath), installDirectory, StringComparison.OrdinalIgnoreCase) ||
    !string.Equals(Path.GetDirectoryName(stagedPath), installDirectory, StringComparison.OrdinalIgnoreCase) ||
    !Path.GetFileName(targetPath).Equals("Viewer.exe", StringComparison.OrdinalIgnoreCase) ||
    !Path.GetFileName(stagedPath).Equals("Viewer.update.exe", StringComparison.OrdinalIgnoreCase) ||
    !File.Exists(stagedPath))
{
    Console.Error.WriteLine("Update paths failed validation.");
    return 2;
}

try
{
    try
    {
        using var viewer = Process.GetProcessById(processId);
        if (!viewer.WaitForExit(60_000))
            throw new TimeoutException("Viewer did not exit in time.");
    }
    catch (ArgumentException)
    {
        // Viewer has already exited.
    }

    var backupPath = targetPath + ".previous";
    if (File.Exists(backupPath)) File.Delete(backupPath);

    try
    {
        File.Replace(stagedPath, targetPath, backupPath, ignoreMetadataErrors: true);
    }
    catch (PlatformNotSupportedException)
    {
        File.Move(targetPath, backupPath, overwrite: true);
        File.Move(stagedPath, targetPath, overwrite: true);
    }

    var start = new ProcessStartInfo
    {
        FileName = targetPath,
        WorkingDirectory = installDirectory,
        UseShellExecute = true
    };
    Process.Start(start);

    try { File.Delete(backupPath); } catch { }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Update failed: {ex.Message}");
    try
    {
        var backupPath = targetPath + ".previous";
        if (File.Exists(backupPath))
        {
            File.Copy(backupPath, targetPath, overwrite: true);
            Process.Start(new ProcessStartInfo
            {
                FileName = targetPath,
                WorkingDirectory = installDirectory,
                UseShellExecute = true
            });
        }
    }
    catch { }
    return 1;
}
