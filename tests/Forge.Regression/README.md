# Regression checks

Run from the repository root:

```powershell
dotnet run --project tests/Forge.Regression/Forge.Regression.csproj
```

The executable exits with a failure if any check fails. It runs Avalonia headlessly, with no live Twitch or OBS connections (OBS tests use a local simulated WebSocket server), and verifies:

- Clicking Edit scrolls both saved-rule forms into view.
- Closed apps remain selected through editing and refreshing, and edited rules emit the save event without creating duplicates.
- Capture edits retain alternative OBS sources and the no-source choice.
- A full blackjack deck contains exactly four cards of each rank and cannot refill mid-hand.
- Wins, losses and ties leave the correct balance, and a tied hand returns the bet and says so.
- A two-card blackjack pays 3:2 unless the dealer also has one.
- Player and dealer share a finite deck; the dealer keeps its original cards and uses consistent labels in opening and final messages.
- Chat commands reply with their placeholders filled in, respect who can use them, and stay quiet during a cooldown.
- Viewers can't use a reply's placeholders to make Forge send another command, Forge doesn't answer its own replies, and Shared Chat messages from other channels are ignored.
- Each command is an automation trigger that survives renaming, a long automation doesn't hold up chat, and stopping the plugin cancels it.
- The command editor tidies names, saves changes, and warns about commands that are repeated or belong to Chat Games or Category Switcher.
- Ad-start notices give the full break length, including leftover seconds.
- A Core update waits for a second open Forge to close. If it never closes, no app file changes, settings are kept, Forge reopens, and the reason is saved for it to show.
- Saved logins survive a restart, are encrypted on disk, and are readable only by the user on Linux.
- Without a keyring nothing is written, the app has a reason to show, and records saved earlier are kept for later.
- Forge on Linux leaves Windows login records alone, and Windows still reads the records it already had.

Set `FORGE_TEST_KEYRING=1` to also check a real desktop keyring. CI does this with GNOME Keyring in a private D-Bus session:

```bash
dbus-run-session -- bash -c 'echo -n test | gnome-keyring-daemon --unlock --components=secrets && FORGE_TEST_KEYRING=1 dotnet run --project tests/Forge.Regression/Forge.Regression.csproj'
```

This writes one entry to the unlocked keyring, so keep it in a private session with a throwaway `HOME`.

Each blackjack hand starts a fresh deck. Simultaneous viewers have independent hands and decks.

The simulated OBS server uses plain TCP sockets because `HttpListener` on Linux leaves the connection open after a WebSocket abort, which does not simulate OBS going away.

OBS checks cover startup while unavailable, reconnecting after abrupt and graceful disconnects, failing in-flight requests, stopping queued retries, disabling automatic recovery, requiring successful identification, and shutdown cleanup.
