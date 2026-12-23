# Plugin developer guide

A Forge plugin is a .NET 10 class library with two JSON files beside it. Forge Core owns the OBS and Twitch connections, the settings screen and the permissions. Your plugin receives all of them through one object, `IForgeContext`.

You can use C#, Visual Basic, F# or any other language that compiles to a .NET library. The template and examples here are in C#. Forge can't load Python, JavaScript or native code directly, but a small .NET plugin can start another program and pass information to it. A plugin with only settings needs no code at all: leave out `entryAssembly` and `entryType`.

Start from [`templates/Forge.PluginTemplate`](../templates/Forge.PluginTemplate). The full API is one file: [`PluginContracts.cs`](../src/Forge.PluginSdk/PluginContracts.cs).

You're welcome to copy and change the plugin template and use the Forge plugin SDK to make your own plugins, and to share or sell the plugins you make. This permission doesn't cover the rest of Forge Tools.

## What a plugin needs

| File | Purpose |
| --- | --- |
| `plugin.json` | The plugin's identity, its entry class and the permissions it asks for |
| `ui.json` | The settings that Forge draws on the plugin's tab |
| Your DLL | One public class that implements `IForgePlugin`, with a constructor that takes no arguments |

Both JSON files must sit at the root of the plugin's folder or ZIP. **Forge silently skips a plugin that has no `ui.json`**, or whose `plugin.json` is invalid.

## Quick start

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

1. Copy `templates/Forge.PluginTemplate` to `plugins/MyPlugin`. The template refers to the SDK by relative path, so keep the copy at that depth inside this repository.
2. Rename `Forge.PluginTemplate.csproj` to `MyPlugin.csproj`, and change the namespace in `Plugin.cs` to `MyPlugin`.
3. In `plugin.json`, set your own `id`, `name` and `author`. Set `entryAssembly` to `MyPlugin.dll` and `entryType` to `MyPlugin.Plugin`.
4. Build it:

   ```shell
   dotnet build plugins/MyPlugin -c Release
   ```

5. Start Forge from source once, so that it creates its `data` folder:

   ```shell
   dotnet run --project src/Forge.App
   ```

6. Copy everything in `plugins/MyPlugin/bin/Release/net10.0` to `src/Forge.App/bin/Debug/net10.0/data/plugins/<your plugin id>`.
7. In Forge, click **Settings > Reload plugins**. Then open your plugin's tab and click **Grant requested permissions**.

Repeat steps 4, 6 and 7 after each change. Forge doesn't lock your DLL, so you can replace it while Forge is running. You only grant permissions again if you ask for new ones.

## plugin.json

```json
{
  "id": "com.example.hello-chat",
  "name": "Hello Chat",
  "version": "0.1.0",
  "description": "Replies when someone says !hello.",
  "author": "Your Name",
  "forgeApi": "2",
  "minimumCoreVersion": "0.6.0",
  "entryAssembly": "MyPlugin.dll",
  "entryType": "MyPlugin.Plugin",
  "ui": "ui.json",
  "permissions": ["twitch.chat.read", "twitch.chat.write", "storage.local"]
}
```

- `id` is lowercase and needs at least two parts, separated by dots or hyphens. Don't change it after release, because settings and automations are stored under it.
- `version` and `minimumCoreVersion` are plain numbers such as `1.2.0`. Suffixes such as `-beta` are rejected.
- `forgeApi` is `"1"` or `"2"`. Use `"2"` for new plugins.
- `minimumCoreVersion` is the oldest Forge release that has the features you use. Automations and secrets need `0.6.0`.

## Talking to Core

Forge calls your class in this order:

| Method | Use it to |
| --- | --- |
| `InitializeAsync(context, …)` | Keep the `IForgeContext` for later |
| `StartAsync` | Subscribe to events, register automations and start background work |
| `StopAsync` | Undo everything that `StartAsync` did |
| `DisposeAsync` | Release anything that's left |

Plugins restart often, for example when the user installs or toggles any plugin. Each start creates a new instance, so save anything you need to keep. `StartAsync` should return quickly, because plugins start one after another.

`IForgeContext` gives you:

| Member | What it's for |
| --- | --- |
| `Events` | Receive events from Core, OBS, Twitch and other plugins, or publish your own |
| `Connections.Obs` | Send any OBS WebSocket 5 request with `RequestAsync` |
| `Connections.Twitch` | Chat, category, ads, chatters and Channel Point rewards |
| `Settings` | Read and write the values from your `ui.json` |
| `Automation` | Offer triggers and actions that users can link together |
| `Secrets` | Store API keys. They're encrypted on Windows and on Linux with a desktop keyring. Otherwise they're kept only until Forge closes, and `CanPersist` is false |
| `DataDirectory` | Your plugin's own folder for files, separate for each profile |

This plugin replies to `!hello` in chat:

```csharp
using Forge.PluginSdk;

namespace MyPlugin;

public sealed class Plugin : IForgePlugin
{
    private IForgeContext? _context;
    private IDisposable? _chat;

    public Task InitializeAsync(IForgeContext context, CancellationToken cancellationToken)
    {
        _context = context;
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _chat = _context!.Events.Subscribe<TwitchChatMessage>(OnChatAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _chat?.Dispose();
        _chat = null;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _chat?.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task OnChatAsync(TwitchChatMessage message)
    {
        if (!_context!.Settings.Get("enabled", true)) return;
        if (!message.Text.Trim().Equals("!hello", StringComparison.OrdinalIgnoreCase)) return;

        var greeting = _context.Settings.Get("greeting", "Hello");
        await _context.Connections.Twitch.SendChatMessageAsync($"{greeting}, {message.UserName}!");
    }
}
```

Event handlers run one after another, so a slow handler delays the plugins behind it. Move long work to a background task, and cancel that task in `StopAsync`.

## Permissions

List every permission your plugin needs in `plugin.json`. **Forge won't start the plugin until the user has granted all of them.** Using something you didn't list throws `UnauthorizedAccessException`.

| Permission | Allows |
| --- | --- |
| `obs.read` | OBS requests that start with `Get` |
| `obs.control` | All OBS requests |
| `twitch.chat.read` | `TwitchChatMessage` events |
| `twitch.chat.write` | Sending chat messages |
| `twitch.chat.moderate` | Deleting chat messages |
| `twitch.chatters.read` | Listing who is connected to chat |
| `twitch.channel.read` | Reading the channel and looking up categories |
| `twitch.channel.manage.broadcast` | Changing the category |
| `twitch.ads.read` | The ad schedule and `TwitchAdBreakStarted` events |
| `twitch.events.read` | Follow, sub, gift, cheer and raid events |
| `twitch.redemptions.read` | Listing rewards, and `TwitchRewardRedeemed` events |
| `twitch.redemptions.manage` | The same, plus creating, editing and deleting rewards, and fulfilling or refunding redemptions |

Names that start with `storage.`, `network.`, `filesystem.` or `system.` are shown to the user but not enforced. Declare them honestly: for example, `storage.local` if you save files, or `network.` plus a short name if you call a web service.

Permissions aren't a sandbox. Plugins run inside Forge's own process and can do anything that a normal program can.

## Settings with ui.json

```json
{
  "sections": [{
    "title": "General",
    "controls": [
      { "type": "toggle", "key": "enabled", "label": "Enable replies", "default": true },
      { "type": "text", "key": "greeting", "label": "Greeting", "default": "Hello" }
    ]
  }]
}
```

| Control | Saved as |
| --- | --- |
| `toggle` | `bool` |
| `text`, `multiline` | `string` |
| `select` | `string`. Give it `options`, each with a `label` and a `value` |
| `credential` | Not in settings. Read it with `Secrets.Load(key)` |
| `obs-scene-source` | An object describing the chosen OBS scene and source |
| `automation-bindings` | Managed by Core. Set `optionsSource` to `trigger` or `action` to show only the automations that use yours |

A section can also have a `description`, `"collapsible": true` and `"initiallyExpanded": false`. The other control types in Core were made for specific Forge plugins.

Three things to watch for:

- **Numbers from a `text` box are strings.** Read them with `Get("seconds", "5")` and parse them. `Get("seconds", 5)` returns the fallback every time.
- **Repeat your defaults in code.** The defaults in `ui.json` only fill in the form, and aren't saved until the user changes something.
- **Read settings when you need them.** `Settings.Changed` fires when your plugin calls `Set`, not when the user edits the tab.

## Working with other plugins

**Automations** let users link one plugin's trigger to another plugin's action, without either plugin knowing about the other. Register yours in `StartAsync`, and dispose of the results in `StopAsync`:

```csharp
_trigger = _context.Automation.RegisterTrigger(
    new("com.example.hello-chat.greeted", "Someone said hello"));

_action = _context.Automation.RegisterAction(
    new("com.example.hello-chat.say", "Say something in chat", "Sends a chat message.",
        [new("text", "Message", Default: "Hello!")]),
    async (invocation, token) =>
    {
        var text = invocation.Configuration.TryGetProperty("text", out var value)
            ? value.GetString() ?? "Hello!"
            : "Hello!";
        await _context.Connections.Twitch.SendChatMessageAsync(text, token);
    });
```

Fire a trigger with any values that actions might use:

```csharp
await _context.Automation.FireAsync("com.example.hello-chat.greeted",
    new Dictionary<string, string> { ["user"] = message.UserName });
```

- Trigger and action IDs must start with your plugin's ID and a dot.
- An action's parameters can be `text`, `multiline`, `select` or `file`. A value is missing from `Configuration` until the user edits it, so apply your default in code, as above.
- Actions receive the trigger's values in `invocation.Variables`. Twitch Redeems sends `user`, `input` and `reward`, among others.

**Shared events** are the other option. For example, Category Switcher publishes `TwitchCategoryChanged`, and Capture Switcher listens for it. Both plugins need the event type from the SDK.

For complete examples, see [Audio Player](../plugins/Forge.AudioPlayer/AudioPlayerPlugin.cs) for an action and [Twitch Redeems](../plugins/Forge.TwitchRedeems/TwitchRedeemsPlugin.cs) for triggers.

## When something goes wrong

- **The plugin's tab is missing.** Check that `plugin.json` is valid and that the file named in `ui` exists.
- **The tab is there, but nothing happens.** Check that the permissions are granted, then read the newest file in `data/logs`. Startup errors are recorded there under your plugin's ID.
- **You need your own logging.** Write to a file in `DataDirectory`. The context has no logger, and Forge has no console window on Windows.

## Packaging

`tools/pack-plugin.ps1` creates the ZIP and prints its SHA-256. It needs PowerShell:

```powershell
./tools/pack-plugin.ps1 -PluginDirectory ./plugins/MyPlugin/bin/Release/net10.0 -OutputPath ./MyPlugin-0.1.0.zip
```

The Plugin Library only lists what's in this repository's [`catalog/catalog.json`](../catalog/catalog.json). To use a plugin that isn't listed, extract its ZIP into `data/plugins/<plugin id>`, reload plugins and grant its permissions.

## Working on Forge itself

```shell
dotnet restore ForgeTools.slnx --configfile NuGet.Config
dotnet build ForgeTools.slnx -c Release --no-restore --warnaserror
dotnet run --project tests/Forge.Regression/Forge.Regression.csproj -c Release --no-build
```

[`AGENTS.md`](../AGENTS.md) covers versioning and releases. Portable `data` folders, tokens and passwords must never be committed.
