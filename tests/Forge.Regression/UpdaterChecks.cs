using System.Diagnostics;
using System.IO.Compression;
using Forge.App;

// Runs the real updater against a throwaway folder. Copies of this test program stand in
// for Forge, so its files are genuinely in use while a copy is running.
internal static class UpdaterChecks
{
    private const string StandInVariable = "FORGE_TEST_STAND_IN";
    private static readonly string Launcher = OperatingSystem.IsWindows() ? "Forge.App.exe" : "Forge.App";

    public static bool IsStandIn => Environment.GetEnvironmentVariable(StandInVariable) is not null;

    public static void StandIn()
    {
        var control = Environment.GetEnvironmentVariable(StandInVariable)!;
        File.WriteAllText(Path.Combine(control, $"started-{Environment.ProcessId}"), "");
        var limit = Stopwatch.StartNew();
        while (limit.Elapsed < TimeSpan.FromMinutes(1) && Directory.Exists(control) && !File.Exists(Path.Combine(control, $"stop-{Environment.ProcessId}")) && !File.Exists(Path.Combine(control, "stop-all")))
            Thread.Sleep(50);
    }

    public static async Task RunAsync()
    {
        await Task.WhenAll(UpdateAsync(secondCloses: true), UpdateAsync(secondCloses: false));
    }

    private static async Task UpdateAsync(bool secondCloses)
    {
        var root = Path.Combine(Path.GetTempPath(), "forge-updater-tests-" + Guid.NewGuid().ToString("N"));
        var app = Path.Combine(root, "app");
        var control = Path.Combine(root, "control");
        var release = Path.Combine(root, "release");
        var package = Path.Combine(root, "update.zip");
        foreach (var directory in new[] { app, control, release, Path.Combine(app, "data") }) Directory.CreateDirectory(directory);
        try
        {
            WriteApp(app, "old");
            WriteApp(release, "new");
            ZipFile.CreateFromDirectory(release, package);
            await File.WriteAllTextAsync(Path.Combine(app, "data", "settings.json"), "mine");

            using var first = Start(app, control);
            using var second = Start(app, control);
            await Until(() => Started(control) == 2, "The stand-in apps did not start");

            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
            foreach (var argument in new[] { UpdaterPath(), first.Id.ToString(), package, app, Launcher }) start.ArgumentList.Add(argument);
            start.Environment[StandInVariable] = control;
            using var updater = Process.Start(start)!;
            await File.WriteAllTextAsync(Path.Combine(control, $"stop-{first.Id}"), "");
            if (secondCloses)
            {
                await first.WaitForExitAsync();
                await Task.Delay(2000);
                await File.WriteAllTextAsync(Path.Combine(control, $"stop-{second.Id}"), "");
            }
            await updater.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(50));

            var cache = Path.Combine(app, "data", "cache");
            var log = await File.ReadAllTextAsync(Path.Combine(cache, "last-update.log"));
            var name = secondCloses ? "Second Forge closing late" : "Second Forge staying open";
            Check(updater.ExitCode == (secondCloses ? 0 : 1), $"{name}: updater exited with {updater.ExitCode}\n{log}");
            Check(await File.ReadAllTextAsync(Path.Combine(app, "a-version.txt")) == (secondCloses ? "new" : "old"), $"{name}: wrong app files\n{log}");
            Check(await File.ReadAllTextAsync(Path.Combine(app, "data", "settings.json")) == "mine", $"{name}: settings changed");
            await Until(() => Started(control) == 3, $"{name}: Forge was not reopened\n{log}");

            var updates = new CoreUpdateService(cache);
            Check(updates.TakeFailureNotice() is null == secondCloses, $"{name}: wrong failure notice");
            Check(updates.TakeFailureNotice() is null, $"{name}: failure notice repeats");
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(control, "stop-all"), "");
            for (var attempt = 0; attempt < 40; attempt++)
            {
                try { Directory.Delete(root, true); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(250); }
            }
        }
    }

    private static void WriteApp(string directory, string version)
    {
        var name = typeof(UpdaterChecks).Assembly.GetName().Name!;
        File.Copy(Path.Combine(AppContext.BaseDirectory, name + (OperatingSystem.IsWindows() ? ".exe" : "")), Path.Combine(directory, Launcher));
        foreach (var extension in new[] { ".dll", ".runtimeconfig.json" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, name + extension), Path.Combine(directory, name + extension));
        File.WriteAllText(Path.Combine(directory, ".forge-root"), "");
        // Sorts before the program files, so it shows whether anything was replaced before the busy one.
        File.WriteAllText(Path.Combine(directory, "a-version.txt"), version);
    }

    private static Process Start(string app, string control)
    {
        var start = new ProcessStartInfo(Path.Combine(app, Launcher)) { UseShellExecute = false };
        start.Environment[StandInVariable] = control;
        return Process.Start(start)!;
    }

    private static string UpdaterPath()
    {
        var framework = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var repository = framework.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(repository, "src", "Forge.Updater", "bin", framework.Parent.Name, framework.Name, "Forge.Updater.dll");
    }

    private static int Started(string control) => Directory.GetFiles(control, "started-*").Length;

    private static async Task Until(Func<bool> condition, string message)
    {
        for (var limit = Stopwatch.StartNew(); limit.Elapsed < TimeSpan.FromSeconds(15); await Task.Delay(50)) if (condition()) return;
        throw new Exception(message);
    }

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
