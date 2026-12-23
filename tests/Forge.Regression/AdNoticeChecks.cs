using System.Reflection;
using Forge.PluginSdk;
using Forge.TimedAnnouncements;

/// <summary>Starts ad breaks of different lengths and reads the notice the plugin sends to chat.</summary>
internal static class AdNoticeChecks
{
    public static async Task RunAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "forge-ad-notice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var context = new Context(folder);
            await using var plugin = new TimedAnnouncementsPlugin();
            await plugin.InitializeAsync(context, CancellationToken.None);
            var adStarted = typeof(TimedAnnouncementsPlugin).GetMethod("OnAdStartedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            foreach (var (seconds, expected) in new[]
            {
                (1, "1 second"), (30, "30 seconds"), (60, "1 minute"), (61, "1 minute 1 second"),
                (90, "1 minute 30 seconds"), (120, "2 minutes"), (150, "2 minutes 30 seconds"), (180, "3 minutes")
            })
            {
                context.Sent.Clear();
                await (Task)adStarted.Invoke(plugin, [new TwitchAdBreakStarted(seconds, DateTimeOffset.UtcNow, true)])!;
                var notice = $"Ads are starting now and will run for {expected}.";
                if (context.Sent.Count != 1 || context.Sent[0] != notice)
                    throw new Exception($"Expected \"{notice}\" for a {seconds} second ad break but sent \"{string.Join("\", \"", context.Sent)}\"");
            }
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine("PASS: ad-start notices include minutes and seconds.");
    }

    private sealed class Context(string folder) : IForgeContext, IForgeConnections, IPluginSettings
    {
        private readonly ITwitchConnection _twitch = DispatchProxy.Create<ITwitchConnection, TwitchProxy>();

        public List<string> Sent => ((TwitchProxy)_twitch).Sent;
        public string PluginId => "test";
        public string DataDirectory => folder;
        public IReadOnlySet<string> GrantedPermissions => new HashSet<string>();
        public IPluginSettings Settings => this;
        public IForgeConnections Connections => this;
        public ITwitchConnection Twitch => _twitch;
        public IObsConnection Obs => throw new NotSupportedException();
        public IForgeEventBus Events => throw new NotSupportedException();
        public IForgeAutomation Automation => throw new NotSupportedException();
        public IPluginSecrets Secrets => throw new NotSupportedException();

        // No spacing between automated messages, so the checks do not wait between notices.
        public T Get<T>(string key, T fallback) => key == "minimumGlobalSpacingSeconds" ? (T)(object)"0" : fallback;
        public void Set<T>(string key, T value) => throw new NotSupportedException();
        public event EventHandler? Changed { add { } remove { } }
    }

    private class TwitchProxy : DispatchProxy
    {
        public List<string> Sent { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Login": return "streamer";
                case nameof(ITwitchConnection.SendChatMessageAsync): Sent.Add((string)args![0]!); return Task.CompletedTask;
                default: throw new NotSupportedException(method.Name);
            }
        }
    }
}
