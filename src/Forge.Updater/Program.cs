using System.Diagnostics;
using System.IO.Compression;

if (args.Length != 4 || !int.TryParse(args[0], out var processId)) return 2;
var package = Path.GetFullPath(args[1]);
var appDirectory = Path.GetFullPath(args[2]).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
var executableName = args[3];
var executable = Path.Combine(appDirectory, executableName);
var marker = Path.Combine(appDirectory, ".forge-root");
if (!File.Exists(marker) || !File.Exists(package) || Path.GetFileName(executableName) != executableName) return 3;

var cache = Path.Combine(appDirectory, "data", "cache");
var runs = Path.Combine(cache, "update-runs");
var runRoot = Path.Combine(runs, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
var backup = Path.Combine(runRoot, "backup");
var staging = Path.Combine(runRoot, "staging");
var logPath = Path.Combine(cache, "last-update.log");
// Forge shows this once at its next start, then deletes it.
var noticePath = Path.Combine(cache, "update-failed.txt");
Directory.CreateDirectory(cache);
var replacing = false;
var parentExited = false;

try
{
    await File.AppendAllTextAsync(logPath, $"{DateTimeOffset.Now:u} Applying update from {package}{Environment.NewLine}");
    TryDeleteFile(noticePath);
    parentExited = await WaitForParentAsync(processId);
    if (!parentExited) throw new IOException("Forge Tools did not close, so the update was not started.");
    // Another open Forge keeps the application files in use, even when its window is hidden or closing.
    if (!await CloseOtherInstancesAsync(appDirectory))
        throw new IOException("Another Forge Tools from this folder is still running.");
    CleanupOldUpdateWork(cache, runs);
    Directory.CreateDirectory(backup);
    Directory.CreateDirectory(staging);
    ExtractValidated(package, staging);
    if (!File.Exists(Path.Combine(staging, executableName)) || !File.Exists(Path.Combine(staging, ".forge-root")))
        throw new InvalidDataException("The staged release is missing its launcher or portable root marker.");

    CopyTopLevel(appDirectory, backup);
    // Nothing is replaced until every file can be, so a busy file cannot leave a mix of two versions.
    await WaitUntilReplaceableAsync(staging, appDirectory);
    // Overlay the release instead of requiring wholesale directory deletion.
    // OneDrive and antivirus/indexing providers can deny deletion of synced
    // directories even when their files remain writable.
    replacing = true;
    CopyTopLevel(staging + Path.DirectorySeparatorChar, appDirectory);
    var launched = Launch() ?? throw new InvalidOperationException("The updated Forge Tools process could not be launched.");
    await Task.Delay(TimeSpan.FromSeconds(5));
    if (launched.HasExited) throw new InvalidOperationException("Updated Forge Tools exited during startup.");
    await LogAsync("Update completed successfully.");
    TryDelete(runRoot);
    return 0;
}
catch (Exception ex)
{
    var restored = true;
    if (replacing)
    {
        try { CopyTopLevel(backup + Path.DirectorySeparatorChar, appDirectory); }
        catch (Exception rollback) { restored = false; await LogAsync($"Rollback failed. The previous files are in {backup}: {rollback}"); }
    }
    await LogAsync($"Update failed{(replacing && restored ? " and was rolled back" : "")}: {ex}");
    var advice = restored
        ? "Forge Tools could not be updated, so you are still on the version you had. Your settings were not changed.\n\nClose every Forge Tools window, open it once, and try again. If it still fails, end any leftover Forge.App or Forge Tools process in Task Manager first."
        : $"Forge Tools could not be updated or fully restored. Your settings were not changed. Download the latest release and extract it over this folder.\n\nThe previous files are in:\n{backup}";
    try { await File.WriteAllTextAsync(noticePath, $"{advice}\n\nReason: {ex.Message}"); } catch { }
    // Always bring Forge back, even when the rollback failed.
    if (parentExited) try { Launch(); } catch (Exception launch) { await LogAsync($"Forge Tools could not be restarted: {launch}"); }
    return 1;
}

Process? Launch() => Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, WorkingDirectory = appDirectory });

async Task LogAsync(string message)
{
    try { await File.AppendAllTextAsync(logPath, $"{DateTimeOffset.Now:u} {message}{Environment.NewLine}"); } catch { }
}

static async Task<bool> WaitForParentAsync(int processId)
{
    Process parent;
    try { parent = Process.GetProcessById(processId); }
    catch (ArgumentException) { return true; } // Already closed.
    using (parent) return await WaitForExitAsync(parent, TimeSpan.FromSeconds(30));
}

static async Task<bool> WaitForExitAsync(Process process, TimeSpan limit)
{
    using var timeout = new CancellationTokenSource(limit);
    try { await process.WaitForExitAsync(timeout.Token); return true; }
    catch (OperationCanceledException) { return false; }
}

static async Task<bool> CloseOtherInstancesAsync(string appDirectory)
{
    var others = Process.GetProcesses().Where(process => process.Id != Environment.ProcessId && RunsFrom(process, appDirectory)).ToArray();
    // Ask normally, never kill: the other window may be finishing work.
    foreach (var process in others) try { process.CloseMainWindow(); } catch { }
    var closed = await Task.WhenAll(others.Select(async process =>
    {
        try { return await WaitForExitAsync(process, TimeSpan.FromSeconds(10)); } catch { return false; }
    }));
    return closed.All(value => value);
}

// Only programs directly in the application folder count. This updater runs from inside data.
static bool RunsFrom(Process process, string appDirectory)
{
    try
    {
        var directory = Path.GetDirectoryName(process.MainModule?.FileName);
        return directory is not null && string.Equals(directory, Path.TrimEndingDirectorySeparator(appDirectory),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
    catch { return false; } // Protected system processes cannot be inspected.
}

static async Task WaitUntilReplaceableAsync(string staging, string appDirectory)
{
    var deadline = DateTime.UtcNow.AddSeconds(10);
    foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
    {
        var relative = Path.GetRelativePath(staging, file);
        if (relative.Split(Path.DirectorySeparatorChar)[0].Equals("data", StringComparison.OrdinalIgnoreCase)) continue;
        var target = Path.Combine(appDirectory, relative);
        while (File.Exists(target))
        {
            try { using (File.Open(target, FileMode.Open, FileAccess.Write, FileShare.None)) { } break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline) { await Task.Delay(250); }
        }
    }
}

static void TryDeleteFile(string path)
{
    try { File.Delete(path); } catch { }
}

// Antivirus and sync providers can hold a file for a moment after it was free.
static void CopyFile(string source, string target)
{
    for (var attempt = 1; ; attempt++)
    {
        try { File.Copy(source, target, true); return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5) { Thread.Sleep(200); }
    }
}

static void CleanupOldUpdateWork(string cache, string runs)
{
    // Legacy fixed work directories may remain locked by antivirus, sync, or
    // indexing providers. Their cleanup must never be required for an update.
    TryDelete(Path.Combine(cache, "update-backup"));
    TryDelete(Path.Combine(cache, "update-staging"));
    if (!Directory.Exists(runs)) return;
    try
    {
        foreach (var directory in Directory.EnumerateDirectories(runs)) TryDelete(directory);
    }
    catch { }
}

static void TryDelete(string path)
{
    try { if (Directory.Exists(path)) Directory.Delete(path, true); }
    catch { }
}

static void CopyTopLevel(string source, string target)
{
    Directory.CreateDirectory(target);
    foreach (var directory in Directory.EnumerateDirectories(source).Where(path => !Path.GetFileName(path).Equals("data", StringComparison.OrdinalIgnoreCase)))
        CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    foreach (var file in Directory.EnumerateFiles(source)) CopyFile(file, Path.Combine(target, Path.GetFileName(file)));
}

static void CopyDirectory(string source, string target)
{
    Directory.CreateDirectory(target);
    foreach (var directory in Directory.EnumerateDirectories(source)) CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    foreach (var file in Directory.EnumerateFiles(source)) CopyFile(file, Path.Combine(target, Path.GetFileName(file)));
}

static void ExtractValidated(string package, string staging)
{
    var root = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    using var archive = ZipFile.OpenRead(package);
    foreach (var entry in archive.Entries)
    {
        var destination = Path.GetFullPath(Path.Combine(staging, entry.FullName));
        if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The update archive contains an unsafe path.");
        if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(destination); continue; }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        entry.ExtractToFile(destination, true);
    }
}
