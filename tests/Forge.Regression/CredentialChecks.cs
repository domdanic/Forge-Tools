using System.Security.Cryptography;
using System.Text;
using Forge.App;

internal static class CredentialChecks
{
    private const string Secret = "refresh-token-value";

    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "forge-credential-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await Records(directory);
            await SessionOnly(directory);
            if (OperatingSystem.IsWindows()) await ExistingWindowsRecords(directory);
            Console.WriteLine("PASS: encrypted login records, tampering, locked and missing keyrings, and separation from Windows records.");
            if (Environment.GetEnvironmentVariable("FORGE_TEST_KEYRING") == "1") await RealKeyring(directory);
        }
        finally { Directory.Delete(directory, true); }
    }

    static async Task Records(string directory)
    {
        var key = RandomNumberGenerator.GetBytes(CredentialVault.KeySize);
        var path = Path.Combine(directory, "twitch.oauth");
        File.WriteAllText(path, "windows record");
        var vault = await Open(new FixedKey(key));
        Check(vault.CanPersist && vault.UnavailableReason is null, "A working key source was reported as unavailable");
        vault.Write(path, Encoding.UTF8.GetBytes(Secret));

        var file = path + ".keyring";
        var record = File.ReadAllBytes(file);
        Check(!Encoding.Latin1.GetString(record).Contains(Secret), "The login was written unencrypted");
        if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Other users can read the login record");
        Check(Text((await Open(new FixedKey(key))).Read(path)) == Secret, "The login did not survive a restart");

        // One record must not be accepted in place of another.
        var other = Path.Combine(directory, "twitch.bot.oauth");
        File.WriteAllBytes(other + ".keyring", record);
        Check(vault.Read(other) is null && !File.Exists(other + ".keyring"), "A swapped login record was accepted");

        record[^1] ^= 1;
        File.WriteAllBytes(file, record);
        Check(vault.Read(path) is null && !File.Exists(file), "A damaged login record was accepted or kept");
        vault.Write(path, Encoding.UTF8.GetBytes(Secret));
        Check((await Open(new FixedKey(RandomNumberGenerator.GetBytes(CredentialVault.KeySize)))).Read(path) is null, "Another device's key opened the login");
        vault.Write(path, Encoding.UTF8.GetBytes(Secret));
        vault.Delete(path);
        Check(!File.Exists(file), "Signing out left the login record behind");
        Check(File.ReadAllText(path) == "windows record", "The Windows login record was changed");
        File.Delete(path);
    }

    static async Task SessionOnly(string directory)
    {
        var key = RandomNumberGenerator.GetBytes(CredentialVault.KeySize);
        new CredentialStore(directory, await Open(new FixedKey(key))).Save("saved", Secret);

        var locked = await Open(new NoKey());
        Check(!locked.CanPersist && locked.UnavailableReason == "it is locked.", "A locked keyring gave no reason");
        var store = new CredentialStore(directory, locked);
        Check(!store.CanPersist && store.Load("saved") is null, "A locked keyring returned a login");
        // Saving a settings form that shows an unreadable secret as empty calls Delete.
        store.Delete("saved");
        Check(new CredentialStore(directory, await Open(new FixedKey(key))).Load("saved") == Secret, "A locked keyring lost an earlier login");

        store.Save("saved", "newer");
        Check(store.Load("saved") == "newer", "A session-only login was not usable");
        Check(Directory.GetFiles(directory).Length == 0, "A session-only login was written to disk, or the outdated one was kept");
        store.Delete("saved");
        Check(store.Load("saved") is null, "A removed session-only login was still available");

        Check((await Open(new BrokenKey())).UnavailableReason is not null, "An unexpected keyring error was not contained");
    }

    static async Task ExistingWindowsRecords(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(directory, "twitch.oauth");
        File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(Secret), null, DataProtectionScope.CurrentUser));
        var vault = CredentialVault.CreateForCurrentSystem();
        await vault.InitializeAsync();
        Check(vault.CanPersist && Text(vault.Read(path)) == Secret, "An existing Windows login could not be read");
        vault.Write(path, Encoding.UTF8.GetBytes("renewed"));
        Check(Text(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser)) == "renewed", "The Windows record format changed");
        vault.Delete(path);
        Check(!File.Exists(path), "Signing out left the Windows login behind");
    }

    static async Task RealKeyring(string directory)
    {
        var path = Path.Combine(directory, "real");
        var first = await Open(new SecretServiceKeySource());
        Check(first.CanPersist, "The desktop keyring was unavailable: " + first.UnavailableReason + " " + first.UnavailableCause);
        first.Write(path, Encoding.UTF8.GetBytes(Secret));
        Check(Text((await Open(new SecretServiceKeySource())).Read(path)) == Secret, "The keyring did not return the same key after a restart");
        Console.WriteLine("PASS: logins survive a restart with a real desktop keyring.");
    }

    static async Task<CredentialVault> Open(ICredentialKeySource source) { var vault = new CredentialVault(source); await vault.InitializeAsync(); return vault; }
    static string? Text(byte[]? data) => data is null ? null : Encoding.UTF8.GetString(data);
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class FixedKey(byte[] key) : ICredentialKeySource { public Task<byte[]> GetKeyAsync() => Task.FromResult(key); }
    private sealed class NoKey : ICredentialKeySource { public Task<byte[]> GetKeyAsync() => throw new CredentialKeyUnavailableException("it is locked."); }
    private sealed class BrokenKey : ICredentialKeySource { public Task<byte[]> GetKeyAsync() => throw new InvalidOperationException("broken"); }
}
