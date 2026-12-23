using Forge.PluginSdk;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace Forge.App;

public sealed class ForgeEventBus : IForgeEventBus
{
    private readonly ConcurrentDictionary<Type, List<Delegate>> _handlers = new();
    public IDisposable Subscribe<T>(Func<T, Task> handler)
    {
        var list = _handlers.GetOrAdd(typeof(T), _ => []);
        lock (list) list.Add(handler);
        return new Subscription(() => { lock (list) list.Remove(handler); });
    }
    public async Task PublishAsync<T>(T message, CancellationToken cancellationToken = default)
    {
        if (!_handlers.TryGetValue(typeof(T), out var list)) return;
        Delegate[] snapshot; lock (list) snapshot = [.. list];
        List<Exception>? failures = null;
        foreach (var handler in snapshot.Cast<Func<T, Task>>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await handler(message); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        if (failures is not null) throw new AggregateException($"{failures.Count} Forge event subscriber(s) failed.", failures);
    }
    private sealed class Subscription(Action dispose) : IDisposable { public void Dispose() => dispose(); }
}

public sealed class ForgeLogger
{
    private readonly string _logPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public ForgeLogger(string logsDirectory) => _logPath = Path.Combine(logsDirectory, $"forge-{DateTime.UtcNow:yyyyMMdd}.log");
    public async Task WriteAsync(string level, string source, string message, Exception? exception = null)
    {
        var safe = Sanitize(message + (exception is null ? "" : $" | {exception.GetType().Name}: {exception.Message}"));
        await _gate.WaitAsync();
        try { await File.AppendAllTextAsync(_logPath, $"{DateTimeOffset.Now:O} [{level}] [{source}] {safe}{Environment.NewLine}"); }
        finally { _gate.Release(); }
    }
    private static string Sanitize(string value) => System.Text.RegularExpressions.Regex.Replace(value, "(?i)(access_token|refresh_token|password|authorization)\\s*[:=]\\s*[^\\s,;]+", "$1=[REDACTED]");
}

public sealed class CredentialStore
{
    private readonly string _directory;
    private readonly CredentialVault _vault;
    private readonly ConcurrentDictionary<string, string> _session = new(StringComparer.Ordinal);
    public CredentialStore(string directory, CredentialVault vault) { _directory = directory; _vault = vault; }
    public bool CanPersist => _vault.CanPersist;
    public void Save(string key, string secret)
    {
        _session[key] = secret;
        _vault.Write(RecordPath(key), System.Text.Encoding.UTF8.GetBytes(secret));
    }
    public string? Load(string key)
    {
        if (_session.TryGetValue(key, out var sessionSecret)) return sessionSecret;
        return _vault.Read(RecordPath(key)) is { } data ? System.Text.Encoding.UTF8.GetString(data) : null;
    }
    public void Delete(string key)
    {
        var known = _session.TryRemove(key, out _);
        // While the keyring is locked, saved secrets look empty in the UI. Saving that form must not erase them.
        if (known || _vault.CanPersist) _vault.Delete(RecordPath(key));
    }
    private string RecordPath(string key) => Path.Combine(_directory, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key))) + ".credential");
}

public sealed record ForgeProfile(string Id, string Name, DateTimeOffset CreatedAt);

public sealed class ProfileManager
{
    private readonly string _directory;
    private readonly string _statePath;
    public string ActiveProfileId { get; private set; }
    public event EventHandler<ProfileChanged>? Changed;
    public ProfileManager(string directory)
    {
        _directory = directory; _statePath = Path.Combine(directory, "active.json");
        ActiveProfileId = LoadActive(); EnsureProfile(ActiveProfileId, ActiveProfileId == "default" ? "Default" : ActiveProfileId);
    }
    public IReadOnlyList<ForgeProfile> List() => Directory.EnumerateDirectories(_directory).Select(path =>
    {
        var info = Path.Combine(path, "profile.json");
        try { return JsonSerializer.Deserialize<ForgeProfile>(File.ReadAllText(info)); } catch { return null; }
    }).Where(x => x is not null).Cast<ForgeProfile>().OrderBy(x => x.Name).ToList();
    public ForgeProfile Create(string name)
    {
        var id = Guid.NewGuid().ToString("N"); return EnsureProfile(id, name.Trim());
    }
    public void Activate(string id)
    {
        if (!Directory.Exists(Path.Combine(_directory, id))) throw new DirectoryNotFoundException("Profile not found.");
        var previous = ActiveProfileId; ActiveProfileId = id;
        File.WriteAllText(_statePath, JsonSerializer.Serialize(new { activeProfileId = id }, new JsonSerializerOptions { WriteIndented = true }));
        Changed?.Invoke(this, new(previous, id));
    }
    public string SettingsDirectory { get { var path = Path.Combine(_directory, ActiveProfileId, "settings"); Directory.CreateDirectory(path); return path; } }
    private ForgeProfile EnsureProfile(string id, string name)
    {
        var path = Path.Combine(_directory, id); Directory.CreateDirectory(path);
        var info = Path.Combine(path, "profile.json");
        if (File.Exists(info)) return JsonSerializer.Deserialize<ForgeProfile>(File.ReadAllText(info))!;
        var profile = new ForgeProfile(id, string.IsNullOrWhiteSpace(name) ? "Untitled profile" : name, DateTimeOffset.UtcNow);
        File.WriteAllText(info, JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true })); return profile;
    }
    private string LoadActive()
    {
        try { using var doc = JsonDocument.Parse(File.ReadAllText(_statePath)); return doc.RootElement.GetProperty("activeProfileId").GetString() ?? "default"; }
        catch { return "default"; }
    }
}
