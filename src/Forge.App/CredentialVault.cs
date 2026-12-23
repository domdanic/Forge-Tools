using System.Security.Cryptography;
using System.Text;

namespace Forge.App;

/// <summary>Supplies the per-user key that encrypts credential records on systems without DPAPI.</summary>
public interface ICredentialKeySource
{
    /// <exception cref="CredentialKeyUnavailableException">No secure store can provide a key right now.</exception>
    Task<byte[]> GetKeyAsync();
}

/// <summary>The message completes the sentence "Forge will forget logins when it closes because ...".</summary>
public sealed class CredentialKeyUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Reads and writes encrypted records inside the portable credentials folder. Windows uses DPAPI. Linux uses
/// AES-GCM with a key held by the desktop keyring. Without either, nothing is written to disk.
/// </summary>
public sealed class CredentialVault
{
    public const int KeySize = 32;
    // Kept apart from the Windows records so a folder shared between systems never damages the other's logins.
    private const string KeyringSuffix = ".keyring";
    private const int NonceSize = 12, TagSize = 16;
    private static readonly byte[] Header = "FORGE1"u8.ToArray();
    private readonly ICredentialKeySource? _keySource;
    private byte[]? _key;
    private Task? _initialization;

    public CredentialVault(ICredentialKeySource? keySource) => _keySource = keySource;
    public static CredentialVault CreateForCurrentSystem() => new(OperatingSystem.IsLinux() ? new SecretServiceKeySource() : null);

    private bool UsesDpapi => _keySource is null && OperatingSystem.IsWindows();
    public bool CanPersist => UsesDpapi || _key is not null;
    /// <summary>Why logins are session-only, or null when they can be saved.</summary>
    public string? UnavailableReason { get; private set; }
    public Exception? UnavailableCause { get; private set; }

    /// <summary>Obtains the encryption key. Never throws: failure leaves the vault session-only with a reason.</summary>
    public Task InitializeAsync() => _initialization ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        if (UsesDpapi) return;
        if (_keySource is null) { UnavailableReason = "saving them securely is not supported on this operating system yet."; return; }
        try
        {
            var key = await Task.Run(_keySource.GetKeyAsync);
            if (key.Length != KeySize) throw new InvalidDataException("The credential key has an unexpected length.");
            _key = key;
        }
        catch (Exception ex)
        {
            UnavailableCause = ex;
            UnavailableReason = ex is CredentialKeyUnavailableException ? ex.Message : "the system keyring returned an error.";
        }
    }

    /// <summary>Saves a record, or removes the outdated one when nothing can be saved securely.</summary>
    public void Write(string path, byte[] data)
    {
        if (UsesDpapi) { File.WriteAllBytes(path, ProtectWindows(data)); return; }
        path += KeyringSuffix;
        if (_key is null) { File.Delete(path); return; }
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var cipher = new byte[data.Length];
        using (var aes = new AesGcm(_key, TagSize)) aes.Encrypt(nonce, data, cipher, tag, RecordName(path));
        var temporary = path + ".tmp";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(temporary, options)) { file.Write(Header); file.Write(nonce); file.Write(tag); file.Write(cipher); }
        File.Move(temporary, path, true);
    }

    /// <summary>Returns the record, or null. Records that can never be decrypted here are removed.</summary>
    public byte[]? Read(string path)
    {
        if (UsesDpapi)
        {
            if (!File.Exists(path)) return null;
            try { return UnprotectWindows(File.ReadAllBytes(path)); }
            catch { File.Delete(path); return null; }
        }
        path += KeyringSuffix;
        // A locked keyring is temporary, so leave the record for the next run.
        if (_key is null || !File.Exists(path)) return null;
        var record = File.ReadAllBytes(path);
        var body = Header.Length + NonceSize + TagSize;
        if (record.Length >= body && record.AsSpan(0, Header.Length).SequenceEqual(Header))
        {
            var data = new byte[record.Length - body];
            try
            {
                using var aes = new AesGcm(_key, TagSize);
                aes.Decrypt(record.AsSpan(Header.Length, NonceSize), record.AsSpan(body), record.AsSpan(Header.Length + NonceSize, TagSize), data, RecordName(path));
                return data;
            }
            catch (CryptographicException) { }
        }
        File.Delete(path);
        return null;
    }

    public void Delete(string path) => File.Delete(UsesDpapi ? path : path + KeyringSuffix);

    // Binding the name stops one record from being passed off as another.
    private static byte[] RecordName(string path) => Encoding.UTF8.GetBytes(Path.GetFileName(path));
    private static byte[] ProtectWindows(byte[] data) => OperatingSystem.IsWindows() ? ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser) : throw new PlatformNotSupportedException();
    private static byte[] UnprotectWindows(byte[] data) => OperatingSystem.IsWindows() ? ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser) : throw new PlatformNotSupportedException();
}
