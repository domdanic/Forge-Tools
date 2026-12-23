using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Forge.App;
using Forge.PluginSdk;

internal static class ObsReconnectChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "forge-obs-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await using var server = new FakeObs();
            var events = new ForgeEventBus();
            var changes = new ConcurrentQueue<bool>();
            using var subscription = events.Subscribe<ObsConnectionChanged>(e => { changes.Enqueue(e.Connected); return Task.CompletedTask; });
            await using var obs = new ObsWebSocketService(events, new ForgeLogger(directory));

            // OBS is unavailable when Forge starts. The first failure must not stop retries.
            server.Available = false;
            try { await obs.ConnectAsync("127.0.0.1", server.Port, "", autoReconnect: true); throw new Exception("Unavailable OBS connected"); }
            catch (WebSocketException) { }
            Check(obs.IsReconnecting && !obs.IsConnected, "Initial failure did not enter retry mode");
            server.Available = true;
            await Until(() => obs.IsConnected);
            Check((await obs.RequestAsync("GetVersion")).GetProperty("ok").GetBoolean(), "Reconnected socket could not serve requests");

            // A dropped socket must fail its pending calls and reconnect to a fresh session.
            var pending = obs.RequestAsync("Hold");
            await Until(() => server.HeldRequests > 0);
            var before = server.Connections;
            server.DropConnections();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("Disconnected request unexpectedly succeeded"); }
            catch (IOException) { }
            await Until(() => obs.IsConnected && server.Connections > before);
            Check(changes.Count(c => c) >= 2 && changes.Contains(false), "Missing connection status events");
            Check((await obs.RequestAsync("GetVersion")).GetProperty("ok").GetBoolean(), "Old receive loop damaged the new session");

            before = server.Connections;
            try { await obs.RequestAsync("Close").WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("Closed request succeeded"); }
            catch (IOException) { }
            await Until(() => obs.IsConnected && server.Connections > before);

            // Explicit Disconnect cancels retries and remains disconnected.
            await obs.DisconnectAsync();
            before = server.Connections;
            await Task.Delay(3500);
            Check(!obs.IsConnected && !obs.IsReconnecting && server.Connections == before, "Manual disconnect reconnected");

            server.Available = false;
            try { await obs.ConnectAsync("127.0.0.1", server.Port, "", autoReconnect: true); }
            catch (WebSocketException) { }
            await obs.DisconnectAsync();
            server.Available = true;
            await Task.Delay(3500);
            Check(server.Connections == before && !obs.IsReconnecting, "Stop reconnecting did not cancel a pending retry");

            // Turning automatic reconnect off keeps the current connection but stops recovery.
            await obs.ConnectAsync("127.0.0.1", server.Port, "", autoReconnect: true);
            obs.SetAutoReconnect(false);
            Check(obs.IsConnected, "Changing reconnect preference disconnected OBS");
            before = server.Connections;
            server.DropConnections();
            await Until(() => !obs.IsConnected);
            await Task.Delay(3500);
            Check(server.Connections == before && !obs.IsReconnecting, "Disabled auto reconnect retried");

            // A TCP/WebSocket handshake alone must never count as authenticated/identified.
            server.RequirePassword = true;
            try { await obs.ConnectAsync("127.0.0.1", server.Port, ""); throw new Exception("Missing password accepted"); }
            catch (UnauthorizedAccessException) { }
            Check(!obs.IsConnected, "Unauthenticated socket reported connected");
            server.RequirePassword = false;
            await obs.ConnectAsync("127.0.0.1", server.Port, "", autoReconnect: true);
            await obs.DisposeAsync();
            before = server.Connections;
            await Task.Delay(3500);
            Check(server.Connections == before && !obs.IsConnected, "Disposed service reconnected");
            Console.WriteLine("PASS: OBS startup retry, dropped-connection recovery, pending request cleanup, manual stop, disabled retry, identification and shutdown.");
        }
        finally { Directory.Delete(directory, true); }
    }

    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!condition()) await Task.Delay(25, timeout.Token);
    }

    private sealed class FakeObs : IAsyncDisposable
    {
        // HttpListener on Linux keeps the TCP connection open after WebSocket.Abort, so own the sockets directly.
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<TcpClient> _sockets = [];
        private readonly ConcurrentBag<Task> _clients = [];
        private readonly Task _worker;
        private int _connections, _heldRequests;
        public int Connections => Volatile.Read(ref _connections);
        public int HeldRequests => Volatile.Read(ref _heldRequests);
        public volatile bool Available = true;
        public volatile bool RequirePassword;
        public int Port { get; }
        public FakeObs()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _worker = AcceptAsync();
        }
        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                    _clients.Add(HandleAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
            catch (Exception) when (_stop.IsCancellationRequested) { }
        }
        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using var connection = client;
                _sockets.Add(client);
                var stream = client.GetStream();
                var key = await ReadHandshakeKey(stream);
                if (!Available) { await stream.WriteAsync("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), _stop.Token); return; }
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), _stop.Token);
                using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
                object hello = RequirePassword
                    ? new { op = 0, d = (object)new { rpcVersion = 1, authentication = new { salt = "salt", challenge = "challenge" } } }
                    : new { op = 0, d = (object)new { rpcVersion = 1 } };
                await Send(socket, hello);
                await Read(socket);
                await Send(socket, new { op = 2, d = new { negotiatedRpcVersion = 1 } });
                Interlocked.Increment(ref _connections);
                while (!_stop.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    var request = await Read(socket);
                    var data = request.GetProperty("d");
                    if (data.GetProperty("requestType").GetString() == "Close") { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "OBS exiting", _stop.Token); return; }
                    if (data.GetProperty("requestType").GetString() == "Hold") { Interlocked.Increment(ref _heldRequests); continue; }
                    await Send(socket, new { op = 7, d = new { requestId = data.GetProperty("requestId").GetString(), requestStatus = new { result = true }, responseData = new { ok = true } } });
                }
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        private async Task<string> ReadHandshakeKey(NetworkStream stream)
        {
            // The client sends nothing after its headers until the handshake completes.
            var request = new StringBuilder();
            var buffer = new byte[4096];
            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var count = await stream.ReadAsync(buffer, _stop.Token);
                if (count == 0) throw new IOException("Disconnected");
                request.Append(Encoding.ASCII.GetString(buffer, 0, count));
            }
            const string header = "Sec-WebSocket-Key:";
            return request.ToString().Split("\r\n").Single(line => line.StartsWith(header, StringComparison.OrdinalIgnoreCase))[header.Length..].Trim();
        }
        private async Task Send(WebSocket socket, object message) => await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, _stop.Token);
        private async Task<JsonElement> Read(WebSocket socket)
        {
            var buffer = new byte[8192];
            var result = await socket.ReceiveAsync(buffer, _stop.Token);
            if (result.MessageType == WebSocketMessageType.Close) throw new IOException("Disconnected");
            using var json = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
            return json.RootElement.Clone();
        }
        public void DropConnections() { foreach (var socket in _sockets) { socket.Client?.Close(0); } }
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel(); DropConnections(); _listener.Stop();
            await _worker; await Task.WhenAll(_clients); _stop.Dispose();
        }
    }
}
