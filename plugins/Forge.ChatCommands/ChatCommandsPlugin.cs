using System.Text.Json;
using System.Text.RegularExpressions;
using Forge.PluginSdk;

namespace Forge.ChatCommands;

public sealed class ChatCommandsPlugin : IForgePlugin
{
    private const int MaximumMessageLength = 500;
    private static readonly TimeSpan EchoWindow = TimeSpan.FromSeconds(30);
    private static readonly Regex Placeholder = new(@"\{(user|target|input|channel)\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _sync = new();
    private readonly Dictionary<string, (string Name, IDisposable Registration)> _triggers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastUsed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _sentCommands = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _running = [];
    private IForgeContext? _context;
    private IDisposable? _chat;
    private IDisposable? _changes;
    private CancellationTokenSource? _lifetime;
    private List<ChatCommand> _commands = [];

    public Task InitializeAsync(IForgeContext context, CancellationToken cancellationToken) { _context = context; return Task.CompletedTask; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        LoadCommands();
        _changes = _context!.Events.Subscribe<ChatCommandsChanged>(_ => { LoadCommands(); return Task.CompletedTask; });
        _chat = _context.Events.Subscribe<TwitchChatMessage>(OnChatAsync);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _chat?.Dispose(); _chat = null;
        _changes?.Dispose(); _changes = null;
        if (_lifetime is not null)
        {
            _lifetime.Cancel();
            Task[] running; lock (_sync) running = [.. _running];
            // Another plugin's action may ignore cancellation, and that should not stop Forge from closing.
            try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); } catch (TimeoutException) { }
            _lifetime.Dispose(); _lifetime = null;
        }
        foreach (var trigger in _triggers.Values) trigger.Registration.Dispose();
        _triggers.Clear();
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    private void LoadCommands()
    {
        var commands = _context!.Settings.Get("commands", new List<ChatCommand>())
            .Where(command => !string.IsNullOrWhiteSpace(command.Id))
            .Select(command => { command.Name = NormalizeName(command.Name); return command; })
            .Where(command => command.Name.Length > 1)
            .DistinctBy(command => command.Id)
            .ToList();
        _commands = commands;

        // Turned-off commands stay registered so their automations don't show a missing trigger.
        foreach (var id in _triggers.Keys.Where(id => commands.All(command => command.Id != id || command.Name != _triggers[id].Name)).ToList())
        {
            _triggers.Remove(id, out var stale);
            stale.Registration.Dispose();
        }
        foreach (var command in commands.Where(command => !_triggers.ContainsKey(command.Id)))
            _triggers[command.Id] = (command.Name, _context.Automation.RegisterTrigger(new(TriggerId(command), $"Chat command: {command.Name}", $"Someone used {command.Name} in chat.")));
    }

    private Task OnChatAsync(TwitchChatMessage message)
    {
        // In a Shared Chat, viewers of the other channels should not control this stream.
        if (!string.IsNullOrWhiteSpace(message.SourceBroadcasterUserId)) return Task.CompletedTask;
        // Some chat extensions add this invisible character so that people can repeat a message.
        var parts = message.Text.Replace("\U000E0000", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !parts[0].StartsWith('!')) return Task.CompletedTask;
        if (WasSentByThisPlugin(string.Join(' ', parts))) return Task.CompletedTask;

        var command = _commands.FirstOrDefault(item => item.Enabled && item.Name.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
        if (command is null || !CanUse(command.Access, message) || !TryStartCooldown(command)) return Task.CompletedTask;

        var input = string.Join(' ', parts.Skip(1));
        var target = parts.Length > 1 ? parts[1].TrimStart('@') : "";
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["user"] = message.UserName, ["user.login"] = message.UserLogin, ["user.id"] = message.UserId,
            ["command"] = command.Name, ["input"] = input, ["target"] = target.Length > 0 ? target : message.UserName,
            ["channel"] = _context!.Connections.Twitch.Login ?? ""
        };

        // An automation can include long delays, and waiting for it here would hold up chat for every plugin.
        var run = RunAsync(command, variables, _lifetime!.Token);
        lock (_sync) _running.Add(run);
        _ = run.ContinueWith(finished => { lock (_sync) _running.Remove(finished); }, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    private async Task RunAsync(ChatCommand command, IReadOnlyDictionary<string, string> variables, CancellationToken cancellationToken)
    {
        try
        {
            var reply = BuildReply(command.Reply, variables);
            if (reply.Length > 0)
            {
                if (reply.StartsWith('!')) RememberSentCommand(reply);
                await _context!.Connections.Twitch.SendChatMessageAsync(reply, cancellationToken);
            }
            WriteStatus($"{variables["user"]} used {command.Name}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        catch (Exception ex) { WriteStatus($"{command.Name} could not reply: {ex.GetBaseException().Message}"); }

        // A failed reply should not stop the rest of a routine.
        try { await _context!.Automation.FireAsync(TriggerId(command), variables, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) { WriteStatus($"{command.Name} automation failed: {ex.GetBaseException().Message}"); }
    }

    private bool TryStartCooldown(ChatCommand command)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (_lastUsed.TryGetValue(command.Id, out var last) && now - last < TimeSpan.FromSeconds(Math.Clamp(command.CooldownSeconds, 0, 86_400))) return false;
            _lastUsed[command.Id] = now;
            return true;
        }
    }

    // Forge often replies from the broadcaster's own account, so its replies come back as broadcaster
    // messages. Ignoring them stops a reply such as "!discord" from setting off commands in a loop.
    private void RememberSentCommand(string reply)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            foreach (var expired in _sentCommands.Where(item => now - item.Value > EchoWindow).Select(item => item.Key).ToList()) _sentCommands.Remove(expired);
            _sentCommands[reply] = now;
        }
    }

    private bool WasSentByThisPlugin(string text)
    {
        lock (_sync) return _sentCommands.Remove(text, out var sentAt) && DateTimeOffset.UtcNow - sentAt <= EchoWindow;
    }

    private static string BuildReply(string? template, IReadOnlyDictionary<string, string> variables)
    {
        template = CollapseSpaces(template ?? "");
        var reply = CollapseSpaces(Placeholder.Replace(template, match => variables[match.Groups[1].Value]));
        // Without this, "{input}" would let a viewer make the broadcaster's account send commands such as !pointsadd.
        if (template.StartsWith('{')) reply = reply.TrimStart('!', '/', '.', ' ');
        if (reply.Length <= MaximumMessageLength) return reply;
        var length = char.IsHighSurrogate(reply[MaximumMessageLength - 1]) ? MaximumMessageLength - 1 : MaximumMessageLength;
        return reply[..length].TrimEnd();
    }

    private static bool CanUse(string? access, TwitchChatMessage message) => access?.ToLowerInvariant() switch
    {
        "everyone" => true,
        "broadcaster" => message.IsBroadcaster,
        _ => message.IsBroadcaster || message.IsModerator
    };

    private static string NormalizeName(string? value)
    {
        var name = CollapseSpaces(value ?? "").Split(' ')[0];
        return name.Length == 0 || name.StartsWith('!') ? name : "!" + name;
    }

    private static string CollapseSpaces(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    private static string TriggerId(ChatCommand command) => $"tools.forge.chat-commands.command.{command.Id}";

    private void WriteStatus(string message)
    {
        try { File.WriteAllText(Path.Combine(_context!.DataDirectory, "status.json"), JsonSerializer.Serialize(new { message, at = DateTimeOffset.UtcNow }, new JsonSerializerOptions { WriteIndented = true })); }
        catch (IOException) { }
    }

    private sealed class ChatCommand
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public string Reply { get; set; } = "";
        public string Access { get; set; } = "everyone";
        public int CooldownSeconds { get; set; } = 10;
    }
}
