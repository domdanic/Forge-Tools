using System.Security.Cryptography;
using System.Text;
using Tmds.DBus.Protocol;

namespace Forge.App;

/// <summary>
/// Keeps Forge's credential key in the desktop keyring through the freedesktop.org Secret Service API, which
/// GNOME Keyring, KWallet and KeePassXC provide. Only the key lives there; the records stay in the Forge folder.
/// </summary>
public sealed class SecretServiceKeySource : ICredentialKeySource
{
    private const string Service = "org.freedesktop.secrets";
    private const string ServicePath = "/org/freedesktop/secrets";
    private const string ServiceInterface = "org.freedesktop.Secret.Service";
    private const string CollectionInterface = "org.freedesktop.Secret.Collection";
    private const string ItemInterface = "org.freedesktop.Secret.Item";
    private const string PromptInterface = "org.freedesktop.Secret.Prompt";
    private const string NoObject = "/";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PromptTimeout = TimeSpan.FromMinutes(2);
    private static readonly Dictionary<string, string> Attributes = new() { ["application"] = "forge-tools", ["purpose"] = "credential-encryption-key" };

    public async Task<byte[]> GetKeyAsync()
    {
        var address = DBusAddress.Session;
        if (string.IsNullOrEmpty(address)) throw NoKeyring();
        using var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(CallTimeout);
            // A plain session is protected by the bus itself, which only this user can connect to.
            var session = await CallAsync(connection, ServicePath, ServiceInterface, "OpenSession", "sv",
                (ref MessageWriter writer) => { writer.WriteString("plain"); writer.WriteVariantString(""); },
                static (Message message, object? _) => { var reader = message.GetBodyReader(); reader.ReadVariantValue(); return reader.ReadObjectPathAsString(); });

            if (await FindAsync(connection, session) is { } existing) return existing;

            // Some keyrings only reveal their items once unlocked, so look again before making a new key.
            var collection = await OpenDefaultCollectionAsync(connection);
            if (await FindAsync(connection, session) is { } unlocked) return unlocked;

            await CreateItemAsync(connection, session, collection, RandomNumberGenerator.GetBytes(CredentialVault.KeySize));
            // Trust only what the keyring gives back, otherwise the next run could not decrypt anything.
            return await FindAsync(connection, session) ?? throw new CredentialKeyUnavailableException("the system keyring did not keep Forge's encryption key.");
        }
        catch (Exception ex) when (ex is DBusConnectFailedException or DBusConnectionException or TimeoutException) { throw NoKeyring(ex); }
        catch (DBusErrorReplyException ex) when (ex.ErrorName == "org.freedesktop.Secret.Error.IsLocked") { throw StillLocked(ex); }
        catch (DBusErrorReplyException ex) when (ex.ErrorName is "org.freedesktop.DBus.Error.ServiceUnknown" or "org.freedesktop.DBus.Error.NameHasNoOwner" || ex.ErrorName.StartsWith("org.freedesktop.DBus.Error.Spawn", StringComparison.Ordinal)) { throw NoKeyring(ex); }
    }

    private static CredentialKeyUnavailableException NoKeyring(Exception? inner = null) => new("no system keyring is available. Install or turn on GNOME Keyring, KWallet or KeePassXC's Secret Service, then restart Forge.", inner);
    private static CredentialKeyUnavailableException StillLocked(Exception? inner = null) => new("the system keyring is locked. Restart Forge and unlock the keyring when asked.", inner);

    private static async Task<byte[]?> FindAsync(DBusConnection connection, string session)
    {
        var (unlocked, locked) = await CallAsync(connection, ServicePath, ServiceInterface, "SearchItems", "a{ss}",
            static (ref MessageWriter writer) => WriteAttributes(ref writer),
            static (Message message, object? _) => { var reader = message.GetBodyReader(); return (reader.ReadArrayOfObjectPath(), reader.ReadArrayOfObjectPath()); });
        var item = unlocked.Concat(locked).Select(path => path.ToString()).FirstOrDefault();
        if (item is null) return null;
        if (unlocked.Length == 0) await UnlockAsync(connection, item);
        var secret = await CallAsync(connection, item, ItemInterface, "GetSecret", "o",
            (ref MessageWriter writer) => writer.WriteObjectPath(session),
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                reader.AlignStruct();
                reader.ReadObjectPathAsString(); reader.ReadArrayOfByte();
                return reader.ReadArrayOfByte();
            });
        var key = new byte[CredentialVault.KeySize];
        // An unreadable entry is reported as missing so that it gets replaced.
        return Convert.TryFromBase64String(Encoding.UTF8.GetString(secret), key, out var length) && length == key.Length ? key : null;
    }

    private static async Task<string> OpenDefaultCollectionAsync(DBusConnection connection)
    {
        var collection = await CallAsync(connection, ServicePath, ServiceInterface, "ReadAlias", "s",
            static (ref MessageWriter writer) => writer.WriteString("default"), ReadPath);
        if (collection != NoObject) { await UnlockAsync(connection, collection); return collection; }

        // First use of the keyring: the desktop asks the user to choose its password.
        var (created, prompt) = await CallAsync(connection, ServicePath, ServiceInterface, "CreateCollection", "a{sv}s",
            static (ref MessageWriter writer) =>
            {
                writer.WriteDictionary(new Dictionary<string, VariantValue> { [CollectionInterface + ".Label"] = "Default keyring" });
                writer.WriteString("default");
            }, ReadTwoPaths);
        if (prompt != NoObject) created = (await PromptAsync(connection, prompt)).GetObjectPathAsString();
        return created;
    }

    private static async Task UnlockAsync(DBusConnection connection, string path)
    {
        var prompt = await CallAsync(connection, ServicePath, ServiceInterface, "Unlock", "ao",
            (ref MessageWriter writer) => writer.WriteArray(new[] { new ObjectPath(path) }),
            static (Message message, object? _) => { var reader = message.GetBodyReader(); reader.ReadArrayOfObjectPath(); return reader.ReadObjectPathAsString(); });
        if (prompt != NoObject) await PromptAsync(connection, prompt);
    }

    private static async Task CreateItemAsync(DBusConnection connection, string session, string collection, byte[] key)
    {
        var (_, prompt) = await CallAsync(connection, collection, CollectionInterface, "CreateItem", "a{sv}(oayays)b",
            (ref MessageWriter writer) =>
            {
                var properties = writer.WriteDictionaryStart();
                writer.WriteDictionaryEntryStart();
                writer.WriteString(ItemInterface + ".Label");
                writer.WriteVariantString("Forge Tools login encryption key");
                writer.WriteDictionaryEntryStart();
                writer.WriteString(ItemInterface + ".Attributes");
                writer.WriteSignature("a{ss}");
                WriteAttributes(ref writer);
                writer.WriteDictionaryEnd(properties);
                writer.WriteStructureStart();
                writer.WriteObjectPath(session);
                writer.WriteArray(Array.Empty<byte>());
                writer.WriteArray(Encoding.UTF8.GetBytes(Convert.ToBase64String(key)));
                writer.WriteString("text/plain");
                writer.WriteBool(true);
            }, ReadTwoPaths);
        if (prompt != NoObject) await PromptAsync(connection, prompt);
    }

    private static async Task<VariantValue> PromptAsync(DBusConnection connection, string prompt)
    {
        var completed = new TaskCompletionSource<(bool Dismissed, VariantValue Result)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = await connection.WatchSignalAsync(Service, prompt, PromptInterface, "Completed",
            static (Message message, object? _) => { var reader = message.GetBodyReader(); return (reader.ReadBool(), reader.ReadVariantValue()); },
            (Exception? error, (bool, VariantValue) result) => { if (error is null) completed.TrySetResult(result); else completed.TrySetException(error); },
            null, false, ObserverFlags.EmitOnConnectionDispose).AsTask().WaitAsync(CallTimeout);
        await CallAsync(connection, prompt, PromptInterface, "Prompt", "s", static (ref MessageWriter writer) => writer.WriteString(""));
        try
        {
            var (dismissed, result) = await completed.Task.WaitAsync(PromptTimeout);
            return dismissed ? throw StillLocked() : result;
        }
        catch (TimeoutException)
        {
            try { await CallAsync(connection, prompt, PromptInterface, "Dismiss", null, null); } catch { }
            throw StillLocked();
        }
    }

    private static void WriteAttributes(ref MessageWriter writer)
    {
        var start = writer.WriteDictionaryStart();
        foreach (var (name, value) in Attributes) { writer.WriteDictionaryEntryStart(); writer.WriteString(name); writer.WriteString(value); }
        writer.WriteDictionaryEnd(start);
    }

    private static string ReadPath(Message message, object? state) => message.GetBodyReader().ReadObjectPathAsString();
    private static (string, string) ReadTwoPaths(Message message, object? state) { var reader = message.GetBodyReader(); return (reader.ReadObjectPathAsString(), reader.ReadObjectPathAsString()); }

    private delegate void WriteBody(ref MessageWriter writer);

    private static Task<T> CallAsync<T>(DBusConnection connection, string path, string @interface, string member, string signature, WriteBody body, MessageValueReader<T> read) =>
        connection.CallMethodAsync(CreateCall(connection, path, @interface, member, signature, body), read, null).WaitAsync(CallTimeout);

    private static Task CallAsync(DBusConnection connection, string path, string @interface, string member, string? signature, WriteBody? body) =>
        connection.CallMethodAsync(CreateCall(connection, path, @interface, member, signature, body)).WaitAsync(CallTimeout);

    private static MessageBuffer CreateCall(DBusConnection connection, string path, string @interface, string member, string? signature, WriteBody? body)
    {
        var writer = connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(Service, path, @interface, member, signature, MessageFlags.None);
            body?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally { writer.Dispose(); }
    }
}
