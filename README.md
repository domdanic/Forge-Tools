# Forge Tools

**Streaming tools in one small app, where you only install what you need.**

Forge Tools connects to OBS and Twitch once, then lets you add the tools you want as plugins. Want your Twitch category to follow the game you're playing? Install that. Don't care about chat games? Leave them out, and they never get in your way.

It started as a personal project: I wanted to automate the stream chores I was tired of doing by hand, without needing to be a programmer to set them up. I'm sharing it in case it's useful to you too.

- **Pick your tools.** Forge starts empty. You add plugins from the built-in Plugin Library.
- **Connect once.** Sign in to Twitch and link OBS in one place, and your plugins share the connection.
- **No installer.** Everything lives in one folder. Move the folder to move your setup, or delete it to remove Forge completely.

## Quick start

### 1. Download and open Forge

**Windows**

1. Download **ForgeTools-win-x64.zip** from the [latest release](https://github.com/domdanic/Forge-Tools/releases/latest).
2. Right-click the ZIP and choose **Extract All**. Put the folder somewhere you own, such as Documents, and not in Program Files.
3. Open the folder and double-click **Forge Tools.exe**.

Windows may warn you that it doesn't recognise the app, because Forge isn't code-signed. If you downloaded it from the link above, choose **More info**, then **Run anyway**.

**Linux**

1. Download **ForgeTools-linux-x64.zip** from the [latest release](https://github.com/domdanic/Forge-Tools/releases/latest) and extract it to a folder you own.
2. Run `./Forge.App` from that folder.

### 2. Connect OBS

1. In OBS (version 28 or newer), open **Tools > WebSocket Server Settings** and tick **Enable WebSocket server**.
2. Click **Show Connect Info** and copy the password.
3. In Forge, open the **Connections** tab, paste the password, and tick **Remember password on this device**.
4. Click **Save OBS settings**, then **Connect**.

If OBS is on the same PC, leave the host and port as they are. From then on, Forge connects by itself when it starts, and reconnects if OBS closes.

### 3. Connect Twitch

1. On the same tab, click **Sign in with Twitch**.
2. Your browser opens a Twitch page. Enter the code Forge shows you and approve the request.

Forge never sees your Twitch password. If you'd like plugin messages to come from a separate bot account, you can connect one here as well.

### 4. Add your first plugin

Open the **Plugin Library** tab, click **Install** on anything you like, and check what it's asking to access. Each plugin gets its own tab with its settings.

## Plugins

| Plugin | What it does | Good to know |
| --- | --- | --- |
| **Category Switcher** | Changes your Twitch category to match the game or app you're using. | Windows only |
| **Capture Switcher** | Points your OBS game and audio capture at the right game when your category changes. | Windows only. Pairs with Category Switcher |
| **Timed Announcements** | Posts recurring chat messages, and lets chat know when ads are coming, starting and over. | |
| **Chat Commands** | Replies to your own commands, such as `!discord`, with a cooldown and a choice of who can use each one. | Commands can also start automations |
| **Chat Games** | Gives viewers points to spend on slots, roulette, blackjack and team boss battles. | Points have no cash value |
| **Stream Recap & Credits** | Collects follows, subs, cheers, raids and more, and turns them into end credits in OBS. | |
| **Link Protection** | Removes links from chat unless you've allowed the site. | Has a test mode that deletes nothing |
| **Twitch Redeems** | Creates Channel Point rewards and makes things happen when viewers redeem them. | Pair it with Audio Player or Text to Speech |
| **Audio Player** | Plays a sound file when something triggers it. | On Linux, needs `ffplay`, `paplay` or `aplay` |
| **Text to Speech** | Reads text aloud using Windows voices, or your own ElevenLabs account. | On Linux, needs ElevenLabs, plus `ffplay` or `paplay` |

Some plugins work together. For example, install **Twitch Redeems** and **Audio Player**, and you can have a Channel Point reward play a sound. You set that up under **Automations** in either plugin's tab.

## Common questions

**How do I update?**
Forge shows a banner when a new version of the app or a plugin is available. Nothing updates until you click it, and your settings are kept.

**Can I move Forge to another PC?**
Yes, copy the whole folder. You'll need to sign in to Twitch and enter your OBS password again, because saved logins only work for the account and PC that saved them.

**Why does Forge ask me to sign in every time on Linux?**
Forge encrypts saved logins with a key from your desktop's keyring, such as GNOME Keyring, KWallet or KeePassXC. If there isn't one, or it stays locked, Forge forgets your logins when you close it instead of saving them unprotected. The **Connections** tab tells you why. Turn on or unlock your keyring, then restart Forge.

**Can I have different setups?**
Yes. Create profiles in the **Settings** tab. Each one keeps its own plugin settings.

**Why can't I edit one of my Channel Point rewards?**
Twitch only lets an app change the rewards that it created. Forge can still react to your other rewards, but you'll need to edit those on Twitch.

**Why did my sound stop playing?**
Audio Player remembers where your file is instead of copying it. If you move or rename the file, choose it again.

**Are plugins safe?**
Forge shows what a plugin asks to access before you install it, and checks that the download matches the one that was published. Plugins are still real programs running on your PC, so only add ones from people you trust.

**Something isn't working. What can I send you?**
In **Settings**, click **Create diagnostics bundle**. It leaves out your settings and logins, but look through it before you share it. Then [open an issue](https://github.com/domdanic/Forge-Tools/issues) and describe what happened.

## Make your own plugin

If you write C# or another .NET language, you can build a plugin for Forge. The [plugin developer guide](docs/plugin-development.md) starts from a ready-made template and covers how a plugin talks to OBS, Twitch and other plugins.
