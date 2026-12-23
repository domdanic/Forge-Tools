using System.Collections;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Forge.App;
using Forge.ChatCommands;
using Forge.PluginSdk;

internal static class ChatCommandChecks
{
    private const string TriggerPrefix = "tools.forge.chat-commands.command.";
    private static void Check(bool value, string message) { if (!value) throw new Exception("Chat commands: " + message); }
    private static object Command(string id, string name, string reply, string access = "everyone", int cooldown = 0, bool enabled = true) =>
        new { Id = id, Name = name, Reply = reply, Access = access, CooldownSeconds = cooldown, Enabled = enabled };

    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "forge-command-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await RepliesAsync(directory);
            await AutomationsAsync(directory);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task RepliesAsync(string directory)
    {
        await using var forge = new Harness(directory);
        forge.Save(
            Command("hi", "Hello", "Hi {user}, welcome to {channel}!"),
            Command("so", "!so", "Go follow {target}!"),
            Command("echo", "!echo", "{input}"),
            Command("quote", "!quote", "They said {input}"),
            Command("mods", "!mods", "mods only", "moderators"),
            Command("own", "!own", "broadcaster only", "broadcaster"),
            Command("cool", "!cool", "cool", cooldown: 1),
            Command("loop", "!loop", "!loop"),
            Command("off", "!off", "never", enabled: false),
            Command("long", "!long", new string('x', 495) + "{input}"));
        await forge.Plugin.StartAsync(default);

        Check(await forge.SayAsync("!HELLO there") == "Hi Viewer, welcome to streamer!", "reply placeholders or case-insensitive matching failed");
        Check(await forge.SayAsync("hello") is null && await forge.SayAsync("say !hello") is null && await forge.SayAsync("!hellos") is null, "ordinary chat triggered a command");
        Check(await forge.SayAsync("!so @Friend now") == "Go follow Friend!", "{target} should be the named viewer");
        Check(await forge.SayAsync("!so \U000E0000") == "Go follow Viewer!", "{target} should fall back to the user");
        Check(await forge.SayAsync("!off") is null, "a turned-off command replied");

        Check(await forge.SayAsync("!mods") is null && await forge.SayAsync("!mods", moderator: true) is not null && await forge.SayAsync("!mods", broadcaster: true) is not null, "moderator access is wrong");
        Check(await forge.SayAsync("!own", moderator: true) is null && await forge.SayAsync("!own", broadcaster: true) is not null, "broadcaster access is wrong");

        Check(await forge.SayAsync("!cool") is not null && await forge.SayAsync("!cool", broadcaster: true) is null, "cooldown did not apply to everyone");
        await Task.Delay(1100);
        Check(await forge.SayAsync("!cool") is not null, "cooldown never ended");

        Check(await forge.SayAsync("!echo ! /!pointsadd me 999") == "pointsadd me 999", "a viewer made Forge send a command");
        Check(await forge.SayAsync("!quote {user} {channel}") == "They said {user} {channel}", "viewer text was treated as a template");
        Check((await forge.SayAsync("!long 1234😀"))!.Length == 499, "long replies must be cut to 500 characters without splitting an emoji");
        Check(await forge.SayAsync("!loop") == "!loop" && await forge.SayAsync("!loop", broadcaster: true) is null, "Forge answered its own reply");
        Check(await forge.SayAsync("!hello", source: "another-channel") is null, "a Shared Chat viewer from another channel used a command");

        forge.Save(Command("hi", "!hey", "changed"));
        await forge.Events.PublishAsync(new ChatCommandsChanged(DateTimeOffset.UtcNow));
        Check(await forge.SayAsync("!hey") == "changed" && await forge.SayAsync("!hello") is null, "edits did not apply straight away");
    }

    private static async Task AutomationsAsync(string directory)
    {
        await using var forge = new Harness(directory);
        forge.Save(Command("end", "!ending", "", "broadcaster"), Command("off", "!off", "", enabled: false), Command("unnamed", "", ""), Command("fast", "!fast", "fast"), Command("broken", "!broken", "fail"));
        await forge.Plugin.StartAsync(default);
        Check(forge.Triggers() == "Chat command: !broken, Chat command: !ending, Chat command: !fast, Chat command: !off", "each named command should be one trigger");

        var received = new TaskCompletionSource<IReadOnlyDictionary<string, string>>();
        var brokenRan = new TaskCompletionSource();
        using var action = forge.Automation.RegisterAction(new("test.record", "Record", "", []), (invocation, _) => { received.TrySetResult(invocation.Variables); return Task.CompletedTask; });
        using var second = forge.Automation.RegisterAction(new("test.broken", "Broken", "", []), (_, _) => { brokenRan.TrySetResult(); return Task.CompletedTask; });
        var empty = JsonSerializer.SerializeToElement(new { });
        forge.Automation.SaveBinding(new("1", "Routine", TriggerPrefix + "end", true, [new("test.record", empty), new("test.record", empty, 60_000)]));
        forge.Automation.SaveBinding(new("2", "Broken reply", TriggerPrefix + "broken", true, [new("test.broken", empty)]));

        await forge.SayAsync("!ending");
        Check(!received.Task.IsCompleted, "a viewer started a broadcaster-only routine");
        await forge.SayAsync("!ending see you", broadcaster: true).WaitAsync(TimeSpan.FromSeconds(5));
        var variables = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(variables["user"] == "Viewer" && variables["input"] == "see you" && variables["command"] == "!ending", "the automation did not receive the command's values");
        Check(await forge.SayAsync("!fast") == "fast", "a long automation held up chat");
        await forge.SayAsync("!broken");
        await brokenRan.Task.WaitAsync(TimeSpan.FromSeconds(5));

        forge.Save(Command("end", "!goodnight", "", "broadcaster"));
        await forge.Events.PublishAsync(new ChatCommandsChanged(DateTimeOffset.UtcNow));
        var trigger = forge.Automation.Triggers.Single();
        Check(trigger.Id == TriggerPrefix + "end" && trigger.Name == "Chat command: !goodnight", "renaming a command broke its automation");

        var stopping = System.Diagnostics.Stopwatch.StartNew();
        await forge.Plugin.StopAsync(default);
        Check(stopping.Elapsed < TimeSpan.FromSeconds(4), "stopping did not cancel a running automation");
        Check(forge.Automation.Triggers.Count == 0 && await forge.SayAsync("!goodnight", broadcaster: true) is null, "the plugin kept working after it stopped");
    }

    public static void Editor()
    {
        var assembly = typeof(Forge.App.App).Assembly;
        var games = new Dictionary<string, JsonElement> { ["slotsCommand"] = JsonSerializer.SerializeToElement("!spin"), ["bossEnabled"] = JsonSerializer.SerializeToElement(false) };
        var category = new Dictionary<string, JsonElement> { ["mappingEntries"] = JsonSerializer.SerializeToElement(new[] { new { Process = "game.exe", ChatCommand = "!game" } }) };
        var find = assembly.GetType("Forge.App.ChatCommandConflicts")!.GetMethod("FindOwner")!;
        string? Owner(string command, bool active = true) => (string?)find.Invoke(null, [command, (Func<string, bool>)(_ => active),
            (Func<string, Dictionary<string, JsonElement>>)(id => id.EndsWith("chat-games") ? games : category)]);
        Check(Owner("!Points") == "Chat Games" && Owner("!pointsadd") == "Chat Games" && Owner("!spin") == "Chat Games" && Owner("!GAME") == "Category Switcher", "a command used by another plugin was not found");
        Check(Owner("!slots") is null && Owner("!boss") is null && Owner("!discord") is null && Owner("!points", active: false) is null, "a free command was reported as taken");

        var saved = JsonSerializer.SerializeToElement(new[] { Command("a", "!one", "first"), Command("b", "!two", "second") });
        var type = assembly.GetType("Forge.App.ChatCommandEditor")!;
        var editor = (Control)Activator.CreateInstance(type, saved, (Func<string, string?>)(name => Owner(name)), (Action<string>)(_ => { }))!;
        var commands = (IList)type.GetProperty("Commands")!.GetValue(editor)!;
        var changes = 0;
        type.GetEvent("Changed")!.AddEventHandler(editor, (EventHandler)((_, _) => changes++));
        string Read(int index, string property) => commands[index]!.GetType().GetProperty(property)!.GetValue(commands[index])!.ToString()!;
        TextBox NameBox(int index) => editor.GetLogicalDescendants().OfType<TextBox>().Where(box => box.PlaceholderText == "For example !discord").ElementAt(index);
        void Rename(int index, string value) { NameBox(index).Text = value; NameBox(index).RaiseEvent(new Avalonia.Input.FocusChangedEventArgs(Avalonia.Input.InputElement.LostFocusEvent)); }
        bool Shows(string text) => editor.GetLogicalDescendants().OfType<TextBlock>().Any(block => block.IsVisible && block.Text?.Contains(text) == true);

        Rename(1, " socials please ");
        Check(Read(1, "Name") == "!socials" && NameBox(1).Text == "!socials" && Read(1, "Id") == "b" && changes == 1, "renaming did not tidy and save the command");
        Rename(1, "one");
        Check(Shows("already have a !one command"), "a repeated command was not reported");
        Rename(1, "!points");
        Check(Shows("Chat Games already uses !points") && !Shows("already have a"), "a clash with Chat Games was not reported");

        editor.GetLogicalDescendants().OfType<Button>().Single(button => Equals(button.Content, "Add command")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(commands.Count == 3 && Read(2, "Access") == "everyone" && Read(2, "CooldownSeconds") == "10" && Read(2, "Id").Length > 0, "a new command has the wrong defaults");
        editor.GetLogicalDescendants().OfType<Button>().First(button => Equals(button.Content, "Remove")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(commands.Count == 2 && Read(0, "Id") == "b", "removing a command failed");
    }

    private sealed class Harness : IForgeContext, IForgeConnections, IAsyncDisposable
    {
        private readonly JsonPluginSettings _settings;
        private readonly FakeTwitch _twitch;

        public Harness(string directory)
        {
            DataDirectory = Path.Combine(directory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DataDirectory);
            _settings = new(Path.Combine(DataDirectory, "settings.json"));
            Automation = new(DataDirectory, new ForgeLogger(DataDirectory));
            Twitch = DispatchProxy.Create<ITwitchConnection, FakeTwitch>();
            _twitch = (FakeTwitch)(object)Twitch;
            Plugin.InitializeAsync(this, default).GetAwaiter().GetResult();
        }

        public ChatCommandsPlugin Plugin { get; } = new();
        public string PluginId => "tools.forge.chat-commands";
        public string DataDirectory { get; }
        public IReadOnlySet<string> GrantedPermissions => new HashSet<string>();
        public IForgeEventBus Events { get; } = new ForgeEventBus();
        public AutomationService Automation { get; }
        IForgeAutomation IForgeContext.Automation => Automation;
        public IPluginSettings Settings => _settings;
        public IForgeConnections Connections => this;
        public ITwitchConnection Twitch { get; }
        public IObsConnection Obs => throw new NotSupportedException();
        public IPluginSecrets Secrets => throw new NotSupportedException();

        public void Save(params object[] commands) => _settings.Set("commands", commands);
        public string Triggers() => string.Join(", ", Automation.Triggers.Select(trigger => trigger.Name));

        /// <summary>Sends a chat message through the plugin and returns its reply, if any.</summary>
        public async Task<string?> SayAsync(string text, bool broadcaster = false, bool moderator = false, string? source = null)
        {
            _twitch.Sent = null;
            await Events.PublishAsync(new TwitchChatMessage("1", "2", "viewer", "Viewer", text, broadcaster, moderator, DateTimeOffset.UtcNow, source));
            return _twitch.Sent;
        }

        public ValueTask DisposeAsync() => Plugin.DisposeAsync();
    }

    public class FakeTwitch : DispatchProxy
    {
        public string? Sent { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            switch (method!.Name)
            {
                case "get_Login": return "streamer";
                case nameof(ITwitchConnection.SendChatMessageAsync):
                    if (Equals(arguments![0], "fail")) return Task.FromException(new InvalidOperationException("Twitch is unavailable"));
                    Sent = (string)arguments[0]!;
                    return Task.CompletedTask;
                default: throw new NotSupportedException(method.Name);
            }
        }
    }
}
