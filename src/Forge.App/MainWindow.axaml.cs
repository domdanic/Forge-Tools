using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Forge.PluginSdk;
using System.Text.Json;

namespace Forge.App;

public sealed partial class MainWindow : Window
{
    private static readonly IBrush PanelBrush = Brush.Parse("#191C22");
    private readonly PluginManager _plugins = new();
    private readonly CredentialVault _vault = CredentialVault.CreateForCurrentSystem();
    private readonly TwitchAuthService _twitch;
    private readonly TwitchAuthService _twitchBot;
    private readonly TwitchOutboundChatService _outboundChat;
    private readonly ForgeEventBus _events = new();
    private readonly ForgeLogger _logger;
    private readonly CredentialStore _credentials;
    private readonly ObsWebSocketService _obs;
    private readonly TwitchChatService _twitchChat;
    private PermissionStore _permissions;
    private PluginRuntimeManager _runtime;
    private readonly CoreUpdateService _updates;
    private readonly DiagnosticsService _diagnostics;
    private AutomationService _automation;
    private CoreRelease? _availableCoreRelease;
    private IReadOnlyList<CatalogPlugin> _availablePluginUpdates = [];
    private readonly Dictionary<string, Dictionary<string, Control>> _fields = [];
    private List<TabItem> _tabs = [];

    private StackPanel? _catalogList;
    private readonly CompanionPreferences _companionPreferences;
    private bool _showCompanionTools;
    private CompanionHomeLayout? _homeCompanionLayout;
    private StackPanel? _libraryCompanions;
    private TextBlock? _twitchStatus;
    private Button? _twitchAction;
    private TextBlock? _twitchBotStatus;
    private Button? _twitchBotAction;
    private TextBlock? _obsStatus;
    private Button? _obsAction;
    private bool _obsStartupAttempted;
    private readonly IDisposable _obsStatusSubscription;

    public MainWindow()
    {
        _companionPreferences = new(_plugins.DataDirectory);
        _showCompanionTools = _companionPreferences.Load();
        _twitch = new(_vault, _plugins.CredentialsDirectory);
        _twitchBot = new(_vault, _plugins.CredentialsDirectory, "twitch.bot.oauth", TwitchAuthService.BotScopes);
        _outboundChat = new(_twitch, _twitchBot);
        _logger = new(_plugins.LogsDirectory);
        _credentials = new(_plugins.CredentialsDirectory, _vault);
        _obs = new(_events, _logger);
        _obsStatusSubscription = _events.Subscribe<ObsConnectionChanged>(_ =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(UpdateObsStatus);
            return Task.CompletedTask;
        });
        _twitchChat = new(_twitch, _events, _logger);
        _permissions = new(_plugins.SettingsDirectory);
        _automation = new(_plugins.SettingsDirectory, _logger);
        _runtime = new(_events, new ForgeConnections(_obs, new TwitchConnectionView(_twitch, _outboundChat)), _permissions, _logger, _plugins.SettingsDirectory, _automation, _credentials);
        _updates = new(_plugins.CacheDirectory);
        _diagnostics = new(_plugins);
        _plugins.Profiles.Changed += async (_, changed) => await _events.PublishAsync(changed);
        InitializeComponent();
        Opened += async (_, _) => { await OpenVaultAsync(); await RefreshAsync(); await ShowFailedUpdateAsync(); };
        Closed += async (_, _) => { await _events.PublishAsync(new ForgeStopping(DateTimeOffset.UtcNow)); await _runtime.DisposeAsync(); await _twitchChat.DisposeAsync(); await _obs.DisposeAsync(); _obsStatusSubscription.Dispose(); };
    }

    private async Task ShowFailedUpdateAsync()
    {
        if (_updates.TakeFailureNotice() is { } notice) await ShowNoticeAsync("Update not installed", notice);
    }

    private async Task OpenVaultAsync()
    {
        // Saved logins are needed before the tabs and plugins load. This is instant unless a keyring asks to be unlocked.
        StatusText.Text = "Opening saved logins. If your keyring asks for its password, unlock it to continue.";
        await _vault.InitializeAsync();
        if (_vault.UnavailableReason is { } reason) await _logger.WriteAsync("WARN", "forge.core", "Logins are kept for this session only because " + reason, _vault.UnavailableCause);
    }

    private async Task RefreshAsync()
    {
        var selectedIndex = MainTabs.SelectedIndex;
        MainTabs.SelectedIndex = -1;
        MainTabs.ItemsSource = null;
        _tabs = [];
        _fields.Clear();
        var installed = _plugins.Discover();
        AddHomeTab(installed);
        AddConnectionsTab();
        AddCatalogTab();
        foreach (var plugin in installed) AddPluginTab(plugin);
        AddSettingsTab();
        MainTabs.ItemsSource = null;
        MainTabs.ItemsSource = _tabs;
        MainTabs.SelectedIndex = Math.Clamp(selectedIndex, 0, _tabs.Count - 1);
        StatusText.Text = $"{installed.Count} plugin{(installed.Count == 1 ? "" : "s")} installed";
        await _runtime.StartAsync(installed.Where(x => _plugins.IsEnabled(x.Manifest.Id)));
        await _events.PublishAsync(new ForgeStarted(DateTimeOffset.UtcNow));
        await CheckCatalogAsync(installed);
        await CheckCoreBannerAsync();
    }

    private void AddHomeTab(IReadOnlyList<InstalledPlugin> installed)
    {
        var panel = NewPanel();
        panel.Children.Add(Heading("Your streaming workshop", 28));
        panel.Children.Add(Secondary("Forge Core stays lean. Install only the tools your setup needs."));
        panel.Children.Add(Card(new TextBlock { Text = $"{installed.Count} installed plugin{(installed.Count == 1 ? "" : "s")}\nForge Plugin API 2", FontSize = 18, LineHeight = 28 }));
        panel.Children.Add(Heading("Installed tools", 20, new(0, 24, 0, 10)));
        if (installed.Count == 0) panel.Children.Add(Secondary("No plugins installed yet. Visit the Plugin Library to add one."));
        foreach (var plugin in installed)
            panel.Children.Add(Card(new TextBlock { Text = $"{plugin.Manifest.Name}  ·  v{plugin.Manifest.Version}\n{plugin.Manifest.Description}", TextWrapping = TextWrapping.Wrap, LineHeight = 22 }));
        panel.Margin = new Thickness(0);
        panel.HorizontalAlignment = HorizontalAlignment.Stretch;
        var companions = CompanionToolsView.Create(false, OpenCompanionWebsiteAsync);
        _homeCompanionLayout = new CompanionHomeLayout(panel, companions) { Margin = new Thickness(22) };
        _homeCompanionLayout.SetRecommendationsVisible(_showCompanionTools);
        AddTab("Home", _homeCompanionLayout);
    }

    private void AddConnectionsTab()
    {
        var panel = NewPanel();
        panel.Children.Add(Heading("Connections", 28));
        panel.Children.Add(Secondary("Connect once in Forge Core. Plugins request permission to use shared services rather than collecting separate credentials."));
        if (_vault.UnavailableReason is { } reason)
            panel.Children.Add(Card(new TextBlock { Text = "Forge will forget your logins when it closes because " + reason, Foreground = Brushes.Goldenrod, TextWrapping = TextWrapping.Wrap }));
        var saved = _plugins.LoadSettings("forge.core.connections");
        _outboundChat.PreferBot = ReadBool(saved, "twitchUseBot", false);

        var obs = new StackPanel();
        var obsHost = Field(obs, "Host", ReadString(saved, "obsHost", "127.0.0.1"));
        var obsPort = Field(obs, "WebSocket port", ReadString(saved, "obsPort", "4455"));
        obs.Children.Add(new TextBlock { Text = "WebSocket password" });
        var obsPassword = new TextBox { PasswordChar = '●', PlaceholderText = "Enter the password configured in OBS", Margin = new(0, 5, 0, 12) };
        obsPassword.Text = _credentials.Load("obs.websocket.password") ?? "";
        obs.Children.Add(obsPassword);
        obs.Children.Add(new TextBlock { Text = "The password is a credential and is never written to the portable settings file.", Foreground = Brushes.LightGray, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(0, -6, 0, 10) });
        var obsAuto = new CheckBox { Content = "Connect automatically on startup and reconnect if OBS disconnects", IsChecked = ReadBool(saved, "obsAutoConnect", true), Margin = new(0, 7, 0, 12) };
        obs.Children.Add(obsAuto);
        var rememberObs = new CheckBox { Content = _credentials.CanPersist ? "Remember password on this device" : "Password cannot be saved securely on this device right now", IsChecked = _credentials.CanPersist && !string.IsNullOrEmpty(obsPassword.Text), IsEnabled = _credentials.CanPersist, Margin = new(0, 0, 0, 12) };
        obs.Children.Add(rememberObs);
        var obsActions = new StackPanel { Orientation = Orientation.Horizontal };
        var saveObs = Button("Save OBS settings");
        saveObs.Click += (_, _) =>
        {
            var current = _plugins.LoadSettings("forge.core.connections");
            SaveConnections(obsHost.Text ?? "127.0.0.1", obsPort.Text ?? "4455", obsAuto.IsChecked ?? false, ReadString(current, "twitchChannel", ""), ReadBool(current, "twitchUseBot", false));
            if (rememberObs.IsChecked == true && !string.IsNullOrEmpty(obsPassword.Text)) _credentials.Save("obs.websocket.password", obsPassword.Text);
            else _credentials.Delete("obs.websocket.password");
            _obs.SetAutoReconnect(obsAuto.IsChecked == true);
            UpdateObsStatus();
            StatusText.Text = "OBS settings saved";
        };
        var connectObs = Button("Connect");
        _obsAction = connectObs;
        _obsStatus = Status("Not connected");
        UpdateObsStatus();
        async Task ToggleObsAsync(bool showError)
        {
            try
            {
                if (_obs.IsConnected || _obs.IsReconnecting) { await _obs.DisconnectAsync(); UpdateObsStatus(); return; }
                connectObs.IsEnabled = false; _obsStatus.Text = "Connecting…";
                if (!int.TryParse(obsPort.Text, out var port)) throw new InvalidOperationException("OBS WebSocket port must be a number.");
                await _obs.ConnectAsync(obsHost.Text ?? "127.0.0.1", port, obsPassword.Text, autoReconnect: obsAuto.IsChecked == true);
                connectObs.Content = "Disconnect"; _obsStatus.Text = "Connected"; _obsStatus.Foreground = Brushes.LightGreen;
            }
            catch (Exception ex) { UpdateObsStatus(); if (showError) await ShowNoticeAsync("OBS connection failed", ex.Message + (_obs.IsReconnecting ? " Forge will keep retrying automatically." : "")); }
            finally { connectObs.IsEnabled = true; }
        }
        connectObs.Click += async (_, _) => await ToggleObsAsync(true);
        obsActions.Children.Add(saveObs); obsActions.Children.Add(connectObs); obsActions.Children.Add(_obsStatus); obs.Children.Add(obsActions);
        panel.Children.Add(ConnectionCard("OBS Studio", "Shared scenes, sources, streaming state, and events through OBS WebSocket.", obs));

        var twitch = new StackPanel();
        var channel = Field(twitch, "Channel name", ReadString(saved, "twitchChannel", ""));
        var twitchActions = new StackPanel { Orientation = Orientation.Horizontal };
        var saveTwitch = Button("Save channel");
        saveTwitch.Click += (_, _) => { var current = _plugins.LoadSettings("forge.core.connections"); SaveConnections(ReadString(current, "obsHost", "127.0.0.1"), ReadString(current, "obsPort", "4455"), ReadBool(current, "obsAutoConnect", true), channel.Text ?? "", ReadBool(current, "twitchUseBot", false)); StatusText.Text = "Twitch channel saved"; };
        _twitchAction = Button("Sign in with Twitch");
        _twitchAction.Click += async (_, _) => await ConnectTwitchAsync();
        _twitchStatus = Status("Checking account…");
        twitchActions.Children.Add(saveTwitch); twitchActions.Children.Add(_twitchAction); twitchActions.Children.Add(_twitchStatus); twitch.Children.Add(twitchActions);
        twitch.Children.Add(Heading("Optional bot account", 17, new(0, 20, 0, 4)));
        twitch.Children.Add(Secondary("Connect a separate Twitch account for messages sent by plugins, such as announcements, game replies, and future chatbot responses. Channel management and events always stay on the broadcaster account."));
        var useBot = new CheckBox { Content = "Send plugin messages through the bot account when it is connected", IsChecked = _outboundChat.PreferBot, Margin = new(0, 0, 0, 10) };
        useBot.IsCheckedChanged += (_, _) =>
        {
            _outboundChat.PreferBot = useBot.IsChecked == true;
            var current = _plugins.LoadSettings("forge.core.connections");
            SaveConnections(ReadString(current, "obsHost", "127.0.0.1"), ReadString(current, "obsPort", "4455"), ReadBool(current, "obsAutoConnect", true), ReadString(current, "twitchChannel", ""), _outboundChat.PreferBot);
            UpdateBotStatus();
            StatusText.Text = _outboundChat.PreferBot ? "Bot account selected for plugin messages" : "Broadcaster selected for plugin messages";
        };
        twitch.Children.Add(useBot);
        var botActions = new StackPanel { Orientation = Orientation.Horizontal };
        _twitchBotAction = Button("Connect bot account");
        _twitchBotAction.Click += async (_, _) => await ConnectTwitchBotAsync();
        var testBot = Button("Send test message");
        testBot.Click += async (_, _) =>
        {
            testBot.IsEnabled = false;
            try
            {
                await _outboundChat.SendChatMessageAsync("Forge Tools connection test.");
                StatusText.Text = $"Test message sent as {_outboundChat.ActiveLogin}";
            }
            catch (Exception ex) { await ShowNoticeAsync("Test message failed", ex.Message); }
            finally { testBot.IsEnabled = true; }
        };
        _twitchBotStatus = Status("Checking bot account…");
        botActions.Children.Add(_twitchBotAction); botActions.Children.Add(testBot); botActions.Children.Add(_twitchBotStatus); twitch.Children.Add(botActions);
        panel.Children.Add(ConnectionCard("Twitch", "Use the broadcaster account for channel control and optionally send plugin messages through a separate bot account.", twitch));
        panel.Children.Add(Heading("Connection permissions", 18, new(0, 22, 0, 4)));
        panel.Children.Add(Secondary("Plugins will declare scopes such as obs.scenes.read or twitch.chat.write. Forge will ask before exposing a shared connection."));
        AddTab("Connections", panel);
        _ = RestoreTwitchAsync();
        _ = RestoreTwitchBotAsync();
        if (!_obsStartupAttempted)
        {
            _obsStartupAttempted = true;
            if (obsAuto.IsChecked == true) _ = ToggleObsAsync(false);
        }
    }

    private void UpdateObsStatus()
    {
        if (_obsStatus is null || _obsAction is null) return;
        _obsStatus.Text = _obs.IsConnected ? "Connected" : _obs.IsReconnecting ? "Waiting for OBS — retrying automatically…" : "Not connected";
        _obsStatus.Foreground = _obs.IsConnected ? Brushes.LightGreen : Brushes.Goldenrod;
        _obsAction.Content = _obs.IsConnected ? "Disconnect" : _obs.IsReconnecting ? "Stop reconnecting" : "Connect";
    }

    private async Task RestoreTwitchAsync()
    {
        try
        {
            var identity = await _twitch.RestoreAsync();
            await SetTwitchIdentityAsync(identity);
            await UpdateTwitchChatStateAsync();
        }
        catch (Exception ex)
        {
            if (_twitchStatus is not null) { _twitchStatus.Text = $"Connection check failed: {ex.Message}"; _twitchStatus.Foreground = Brushes.OrangeRed; }
        }
    }

    private async Task RestoreTwitchBotAsync()
    {
        try
        {
            await _twitchBot.RestoreAsync();
            UpdateBotStatus();
        }
        catch (Exception ex)
        {
            if (_twitchBotStatus is not null) { _twitchBotStatus.Text = $"Bot check failed: {ex.Message}"; _twitchBotStatus.Foreground = Brushes.OrangeRed; }
        }
    }

    private async Task ConnectTwitchBotAsync()
    {
        if (_twitchBotAction?.Tag is TwitchIdentity)
        {
            await _twitchBot.SignOutAsync();
            UpdateBotStatus();
            StatusText.Text = "Signed out of the Twitch bot account";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        Window? dialog = null;
        try
        {
            _twitchBotAction!.IsEnabled = false;
            _twitchBotStatus!.Text = "Requesting bot activation code…";
            var authorization = await _twitchBot.BeginAsync(cancellation.Token);
            var code = new TextBlock { Text = authorization.UserCode, FontSize = 32, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brush.Parse("#F06432"), Margin = new(0, 10, 0, 10) };
            var progress = new TextBlock { Text = "Waiting for bot authorization…", Foreground = Brushes.LightGray, HorizontalAlignment = HorizontalAlignment.Center };
            var open = Button("Open Twitch activation page"); open.HorizontalAlignment = HorizontalAlignment.Center; open.Click += async (_, _) => await Launcher.LaunchUriAsync(authorization.VerificationUri);
            var cancel = Button("Cancel"); cancel.HorizontalAlignment = HorizontalAlignment.Center;
            dialog = new Window { Title = "Connect Twitch bot", Width = 500, SizeToContent = SizeToContent.Height, CanResize = false, Content = new StackPanel { Margin = new(24), Children = { Heading("Connect a bot account", 24), Secondary("Sign in to the separate Twitch account you want Forge plugins to speak through. Forge requests only permission to send chat messages and never sees the account password."), code, open, progress, cancel } } };
            cancel.Click += (_, _) => { cancellation.Cancel(); dialog.Close(); };
            dialog.Closed += (_, _) => cancellation.Cancel();
            _ = Launcher.LaunchUriAsync(authorization.VerificationUri);
            var completion = _twitchBot.CompleteAsync(authorization, cancellation.Token);
            var showing = dialog.ShowDialog(this);
            var identity = await completion;
            cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
            dialog.Close();
            await showing;
            UpdateBotStatus();
            StatusText.Text = $"Connected Twitch bot account {identity.Login}";
        }
        catch (OperationCanceledException) { UpdateBotStatus(); }
        catch (Exception ex) { if (dialog?.IsVisible == true) dialog.Close(); UpdateBotStatus(); await ShowNoticeAsync("Twitch bot connection failed", ex.Message); }
        finally { if (_twitchBotAction is not null) _twitchBotAction.IsEnabled = true; }
    }

    private void UpdateBotStatus()
    {
        if (_twitchBotStatus is null || _twitchBotAction is null) return;
        var identity = _twitchBot.Identity;
        _twitchBotAction.Tag = identity;
        _twitchBotAction.Content = identity is null ? "Connect bot account" : "Disconnect bot";
        _twitchBotStatus.Text = identity is null
            ? (_outboundChat.PreferBot ? "Not connected; broadcaster will be used" : "Not connected")
            : (_outboundChat.PreferBot ? $"Sending as {identity.Login}" : $"Connected as {identity.Login}; broadcaster selected");
        _twitchBotStatus.Foreground = identity is null ? Brushes.Goldenrod : Brushes.LightGreen;
    }

    private async Task ConnectTwitchAsync()
    {
        if (_twitchAction?.Tag is TwitchIdentity)
        {
            await _twitchChat.StopAsync();
            await _twitch.SignOutAsync();
            await SetTwitchIdentityAsync(null);
            StatusText.Text = "Signed out of Twitch";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        Window? dialog = null;
        try
        {
            _twitchAction!.IsEnabled = false;
            _twitchStatus!.Text = "Requesting activation code…";
            var authorization = await _twitch.BeginAsync(cancellation.Token);
            var code = new TextBlock { Text = authorization.UserCode, FontSize = 32, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brush.Parse("#F06432"), Margin = new(0, 10, 0, 10) };
            var progress = new TextBlock { Text = "Waiting for authorization…", Foreground = Brushes.LightGray, HorizontalAlignment = HorizontalAlignment.Center };
            var open = Button("Open Twitch activation page");
            open.HorizontalAlignment = HorizontalAlignment.Center;
            open.Click += async (_, _) => await Launcher.LaunchUriAsync(authorization.VerificationUri);
            var cancel = Button("Cancel"); cancel.HorizontalAlignment = HorizontalAlignment.Center;
            dialog = new Window { Title = "Connect Twitch", Width = 500, SizeToContent = SizeToContent.Height, CanResize = false, Content = new StackPanel { Margin = new(24), Children = { Heading("Connect Forge to Twitch", 24), Secondary("Open Twitch, enter this code, and approve the requested permissions. Forge never sees your Twitch password."), code, open, progress, cancel } } };
            cancel.Click += (_, _) => { cancellation.Cancel(); dialog.Close(); };
            dialog.Closed += (_, _) => cancellation.Cancel();
            _ = Launcher.LaunchUriAsync(authorization.VerificationUri);
            var completion = _twitch.CompleteAsync(authorization, cancellation.Token);
            var showing = dialog.ShowDialog(this);
            var identity = await completion;
            cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
            dialog.Close();
            await showing;
            await SetTwitchIdentityAsync(identity);
            await UpdateTwitchChatStateAsync();
            StatusText.Text = $"Connected to Twitch as {identity.Login}";
        }
        catch (OperationCanceledException) { await SetTwitchIdentityAsync(null); }
        catch (Exception ex) { if (dialog?.IsVisible == true) dialog.Close(); await SetTwitchIdentityAsync(null); await ShowNoticeAsync("Twitch connection failed", ex.Message); }
        finally { if (_twitchAction is not null) _twitchAction.IsEnabled = true; }
    }

    private async Task SetTwitchIdentityAsync(TwitchIdentity? identity)
    {
        if (_twitchStatus is not null && _twitchAction is not null)
        {
            _twitchAction.Tag = identity;
            _twitchAction.Content = identity is null ? "Sign in with Twitch" : "Sign out";
            _twitchStatus.Text = identity is null ? "Signed out" : $"Connected as {identity.Login}";
            _twitchStatus.Foreground = identity is null ? Brushes.Goldenrod : Brushes.LightGreen;
        }
        UpdateBotStatus();
        try { await _events.PublishAsync(new TwitchConnectionChanged(identity is not null, identity?.Login)); }
        catch (Exception ex) { await _logger.WriteAsync("WARN", "forge.core.twitch", "A plugin failed while handling the Twitch connection change.", ex); }
    }

    private async Task UpdateTwitchChatStateAsync()
    {
        var active = _plugins.Discover().Where(plugin =>
            _plugins.IsEnabled(plugin.Manifest.Id) &&
            plugin.Manifest.Permissions.All(permission => _permissions.Allows(plugin.Manifest.Id, permission))).ToList();
        var includeChat = active.Any(plugin => plugin.Manifest.Permissions.Contains("twitch.chat.read", StringComparer.OrdinalIgnoreCase));
        var includeAds = active.Any(plugin => plugin.Manifest.Permissions.Contains("twitch.ads.read", StringComparer.OrdinalIgnoreCase));
        var includeRecapEvents = active.Any(plugin => plugin.Manifest.Permissions.Contains("twitch.events.read", StringComparer.OrdinalIgnoreCase));
        var includeRedemptions = active.Any(plugin => plugin.Manifest.Permissions.Contains("twitch.redemptions.read", StringComparer.OrdinalIgnoreCase) || plugin.Manifest.Permissions.Contains("twitch.redemptions.manage", StringComparer.OrdinalIgnoreCase));
        if (_twitch.Identity is not null && (includeChat || includeAds || includeRecapEvents || includeRedemptions)) await _twitchChat.StartAsync(includeChat, includeAds, includeRecapEvents, includeRedemptions);
        else await _twitchChat.StopAsync();
    }

    private void SaveConnections(string host, string port, bool autoConnect, string channel, bool useBot) =>
        _plugins.SaveSettings("forge.core.connections", new Dictionary<string, object?> { ["obsHost"] = host, ["obsPort"] = port, ["obsAutoConnect"] = autoConnect, ["twitchChannel"] = channel, ["twitchUseBot"] = useBot });

    private void AddCatalogTab()
    {
        var panel = NewPanel();
        panel.Children.Add(Heading("Plugin Library", 26));
        panel.Children.Add(Secondary("Curated plugins appear here. Community packages remain installable without being endorsed."));
        _catalogList = new StackPanel { Margin = new(0, 20, 0, 0) };
        _catalogList.Children.Add(new TextBlock { Text = "Checking for available plugins and updates…" });
        panel.Children.Add(_catalogList);
        _libraryCompanions = CompanionToolsView.Create(true, OpenCompanionWebsiteAsync);
        _libraryCompanions.IsVisible = _showCompanionTools;
        panel.Children.Add(_libraryCompanions);
        AddTab("Plugin Library", panel);
    }

    private async Task CheckCatalogAsync(IReadOnlyList<InstalledPlugin> installed)
    {
        if (_catalogList is null) return;
        _catalogList.Children.Clear();
        try
        {
            var catalog = await _plugins.LoadCatalogAsync(Path.Combine(AppContext.BaseDirectory, "catalog.json"));
            if (catalog.Plugins.Count == 0) { _catalogList.Children.Add(Secondary("No plugins are currently available from this catalogue.")); return; }
            var pluginUpdates = new List<CatalogPlugin>();
            foreach (var item in catalog.Plugins)
            {
                var current = installed.FirstOrDefault(x => x.Manifest.Id == item.Id);
                var compatible = PluginManager.IsCoreCompatible(item.MinimumCoreVersion);
                var hasUpdate = current is not null && Version.TryParse(current.Manifest.Version, out var installedVersion) && Version.TryParse(item.Version, out var catalogVersion) && catalogVersion > installedVersion;
                if (hasUpdate && item.Available) pluginUpdates.Add(item);
                var action = !compatible ? $"Requires Core {item.MinimumCoreVersion}" : !item.Available ? "Coming soon" : current is null ? "Install" : hasUpdate ? "Update" : "Installed";
                var row = new Grid { ColumnDefinitions = new("*,Auto"), Background = PanelBrush, Margin = new(0, 0, 0, 10) };
                row.Children.Add(new TextBlock { Text = $"{item.Name}  {item.Version}\n{item.Description}", Margin = new(14), TextWrapping = TextWrapping.Wrap });
                var button = Button(action); button.IsEnabled = compatible && action is not "Installed" and not "Coming soon"; button.Tag = item; button.SetValue(Grid.ColumnProperty, 1); button.Click += Install_Click; row.Children.Add(button);
                _catalogList.Children.Add(row);
            }
            _availablePluginUpdates = pluginUpdates;
            ShowUpdateBanner();
        }
        catch (Exception ex) { _catalogList.Children.Add(new TextBlock { Text = $"Catalog check failed: {ex.Message}", Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap }); }
    }

    private async Task CheckCoreBannerAsync()
    {
        try
        {
            using var source = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "update-source.json")));
            _availableCoreRelease = await _updates.CheckAsync(source.RootElement.GetProperty("repository").GetString() ?? "");
            ShowUpdateBanner();
        }
        catch (Exception ex) { await _logger.WriteAsync("WARN", "forge.core.updates", "Background Core update check failed.", ex); }
    }

    private void ShowUpdateBanner()
    {
        var core = _availableCoreRelease;
        var pluginUpdates = _availablePluginUpdates;
        if (core is null && pluginUpdates.Count == 0) { UpdateBanner.IsVisible = false; return; }
        var parts = new List<string>();
        if (core is not null) parts.Add($"Forge Tools {core.Version} is available");
        if (pluginUpdates.Count > 0) parts.Add(pluginUpdates.Count == 1 ? $"{pluginUpdates[0].Name} has an update" : $"{pluginUpdates.Count} plugin updates are available");
        UpdateBannerText.Text = string.Join(" · ", parts);
        UpdateBannerAction.Content = core is not null ? "Update Core" : "View updates";
        UpdateBannerAction.Click -= UpdateBannerAction_Click;
        UpdateBannerAction.Click += UpdateBannerAction_Click;
        UpdateBanner.IsVisible = true;
    }

    private async void UpdateBannerAction_Click(object? sender, RoutedEventArgs e)
    {
        if (_availableCoreRelease is not null) await InstallCoreUpdateAsync(_availableCoreRelease);
        else MainTabs.SelectedIndex = _tabs.FindIndex(x => Equals(x.Header, "Plugin Library"));
    }

    private async Task InstallCoreUpdateAsync(CoreRelease release)
    {
        var notes = CoreUpdateService.GetReleaseSynopsis(release.ReleaseNotes);
        if (!await ConfirmAsync("Core update available", $"Forge Tools {release.Version} is available.\n\n{notes}\n\nDownload, verify, install, and restart now? Your portable data will be preserved and the current application files will be kept for rollback.", "Update & Restart")) return;
        try { StatusText.Text = $"Downloading and verifying Forge Tools {release.Version}…"; var package = await _updates.DownloadAndStageAsync(release); StatusText.Text = "Update verified. Restarting Forge Tools…"; _updates.ApplyWithUpdater(package); Close(); }
        catch (Exception ex) { await ShowNoticeAsync("Update failed", ex.Message); }
    }

    private async void Install_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CatalogPlugin plugin } button) return;
        var permissionText = plugin.Id + " requests installation from the curated catalog."
            + (plugin.Permissions.Length == 0 ? "\n\nNo shared-service permissions are declared." : "\n\nRequested permissions:\n" + string.Join("\n", plugin.Permissions.Select(x => "• " + x)))
            + "\n\nContinue?";
        if (!await ConfirmAsync("Install plugin", permissionText, "Allow & Install")) return;
        button.IsEnabled = false; button.Content = "Installing…";
        try
        {
            await _runtime.StopAsync();
            await _plugins.InstallAsync(plugin);
            _permissions.Set(plugin.Id, plugin.Permissions);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            await _logger.WriteAsync("ERROR", "forge.core.plugins", $"Installation of {plugin.Id} failed.", ex);
            await _runtime.StartAsync(_plugins.Discover().Where(x => _plugins.IsEnabled(x.Manifest.Id)));
            await ShowNoticeAsync("Plugin installation failed", ex.Message);
            button.IsEnabled = true;
            button.Content = "Retry";
        }
    }

    private void AddPluginTab(InstalledPlugin plugin)
    {
        var panel = NewPanel();
        panel.Children.Add(Heading(plugin.Manifest.Name, 26));
        panel.Children.Add(Secondary($"{plugin.Manifest.Description}\n{plugin.Manifest.Author} · v{plugin.Manifest.Version}"));
        if (!PluginManager.IsCoreCompatible(plugin.Manifest.MinimumCoreVersion))
        {
            panel.Children.Add(new TextBlock { Text = $"This plugin requires Forge Tools {plugin.Manifest.MinimumCoreVersion} or newer. Update Core to enable it.", Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap });
            AddTab(plugin.Manifest.Name, panel);
            return;
        }
        var management = new StackPanel { Orientation = Orientation.Horizontal };
        var enabled = new CheckBox { Content = "Enabled", IsChecked = _plugins.IsEnabled(plugin.Manifest.Id), VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) };
        enabled.IsCheckedChanged += async (_, _) => { _plugins.SetEnabled(plugin.Manifest.Id, enabled.IsChecked == true); await _runtime.StartAsync(_plugins.Discover().Where(x => _plugins.IsEnabled(x.Manifest.Id))); await UpdateTwitchChatStateAsync(); StatusText.Text = $"{plugin.Manifest.Name} {(enabled.IsChecked == true ? "enabled" : "disabled")}"; };
        var uninstall = Button("Uninstall");
        uninstall.Click += async (_, _) => { if (!await ConfirmAsync("Uninstall plugin", $"Remove {plugin.Manifest.Name}? Its profile settings will be kept.", "Remove")) return; await _runtime.StopAsync(); _plugins.Remove(plugin.Manifest.Id); await RefreshAsync(); };
        var export = Button("Export settings");
        export.Click += async (_, _) => await ExportPluginSettingsAsync(plugin);
        var import = Button("Import settings");
        import.Click += async (_, _) => await ImportPluginSettingsAsync(plugin);
        management.Children.Add(enabled); management.Children.Add(export); management.Children.Add(import); management.Children.Add(uninstall); panel.Children.Add(management);
        if (plugin.Manifest.Permissions.Length > 0)
        {
            panel.Children.Add(Heading("Permissions", 17, new(0, 8, 0, 4)));
            panel.Children.Add(Secondary(string.Join("\n", plugin.Manifest.Permissions.Select(x => "• " + x))));
            var granted = plugin.Manifest.Permissions.All(x => _permissions.Allows(plugin.Manifest.Id, x));
            var permissionButton = Button(granted ? "Permissions granted" : "Grant requested permissions"); permissionButton.IsEnabled = !granted; permissionButton.HorizontalAlignment = HorizontalAlignment.Left;
            permissionButton.Click += async (_, _) => { _permissions.Set(plugin.Manifest.Id, plugin.Manifest.Permissions); permissionButton.Content = "Permissions granted"; permissionButton.IsEnabled = false; await _runtime.StartAsync(_plugins.Discover()); await UpdateTwitchChatStateAsync(); StatusText.Text = $"Permissions granted to {plugin.Manifest.Name}"; };
            panel.Children.Add(permissionButton);
        }
        var settings = _plugins.LoadSettings(plugin.Manifest.Id);
        var fields = new Dictionary<string, Control>();
        foreach (var section in plugin.Ui.Sections)
        {
            if (section.Collapsible)
            {
                var sectionPanel = new StackPanel { Margin = new(0, 6, 0, 8) };
                if (!string.IsNullOrWhiteSpace(section.Description)) sectionPanel.Children.Add(Secondary(section.Description));
                foreach (var spec in section.Controls) AddControl(sectionPanel, fields, settings, spec, plugin.Manifest.Id);
                panel.Children.Add(new Expander
                {
                    Header = Heading(section.Title, 19),
                    Content = sectionPanel,
                    IsExpanded = section.InitiallyExpanded,
                    Margin = new(0, 10, 0, 0)
                });
            }
            else
            {
                panel.Children.Add(Heading(section.Title, 19, new(0, 14, 0, 8)));
                if (!string.IsNullOrWhiteSpace(section.Description)) panel.Children.Add(Secondary(section.Description));
                foreach (var spec in section.Controls) AddControl(panel, fields, settings, spec, plugin.Manifest.Id);
            }
        }
        _fields[plugin.Manifest.Id] = fields;
        var save = Button("Save settings"); save.HorizontalAlignment = HorizontalAlignment.Left; save.Margin = new(0, 20, 0, 0); save.Click += (_, _) => SavePlugin(plugin.Manifest.Id); panel.Children.Add(save);
        AddTab(plugin.Manifest.Name, panel);
    }

    private void AddSettingsTab()
    {
        var panel = NewPanel(); panel.Children.Add(Heading("Forge settings", 26));
        panel.Children.Add(Secondary("Forge is always portable. Plugins, settings, profiles, logs, cache, and encrypted credential records stay inside this Forge folder."));
        panel.Children.Add(Heading("Preferences", 18));
        var showCompanions = new CheckBox { Content = "Show companion tool recommendations", IsChecked = _showCompanionTools };
        var restoringPreference = false;
        showCompanions.IsCheckedChanged += async (_, _) =>
        {
            if (restoringPreference) return;
            var enabled = showCompanions.IsChecked == true;
            try { _companionPreferences.Save(enabled); }
            catch (Exception ex)
            {
                restoringPreference = true;
                showCompanions.IsChecked = _showCompanionTools;
                restoringPreference = false;
                await ShowNoticeAsync("Preferences not saved", ex.Message);
                return;
            }
            _showCompanionTools = enabled;
            _homeCompanionLayout?.SetRecommendationsVisible(enabled);
            if (_libraryCompanions is not null) _libraryCompanions.IsVisible = enabled;
        };
        panel.Children.Add(showCompanions);
        panel.Children.Add(Secondary("Display recommended community tools on Home and in the Plugin Library."));
        panel.Children.Add(Heading("Portable data folder", 18)); panel.Children.Add(Secondary(_plugins.DataDirectory));
        var open = Button("Open Forge data folder"); open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Click += async (_, _) => await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(_plugins.DataDirectory)); panel.Children.Add(open);
        panel.Children.Add(Secondary("Copy the Forge folder to move your setup. Authenticated services may require reconnection because credential encryption is device-bound. Delete the folder to remove everything."));
        panel.Children.Add(Heading("Profiles", 18, new(0, 22, 0, 4)));
        panel.Children.Add(Secondary("Profiles keep separate plugin settings and permission grants for different channels or streaming setups."));
        var profileItems = _plugins.Profiles.List().Select(x => new ComboBoxItem { Content = x.Name, Tag = x.Id }).ToList();
        var profileSelect = new ComboBox { ItemsSource = profileItems, SelectedItem = profileItems.FirstOrDefault(x => Equals(x.Tag, _plugins.Profiles.ActiveProfileId)), MinWidth = 260 };
        panel.Children.Add(profileSelect);
        var profileActions = new StackPanel { Orientation = Orientation.Horizontal };
        var activate = Button("Activate profile");
        activate.Click += async (_, _) =>
        {
            if (profileSelect.SelectedItem is not ComboBoxItem { Tag: string id } || id == _plugins.Profiles.ActiveProfileId) return;
            await _runtime.DisposeAsync(); _plugins.Profiles.Activate(id);
            _permissions = new(_plugins.SettingsDirectory); _automation = new(_plugins.SettingsDirectory, _logger); _runtime = new(_events, new ForgeConnections(_obs, new TwitchConnectionView(_twitch, _outboundChat)), _permissions, _logger, _plugins.SettingsDirectory, _automation, _credentials);
            await RefreshAsync(); StatusText.Text = "Profile activated";
        };
        var create = Button("Create profile");
        create.Click += async (_, _) =>
        {
            var name = await PromptAsync("Create profile", "Profile name"); if (string.IsNullOrWhiteSpace(name)) return;
            var profile = _plugins.Profiles.Create(name); profileItems.Add(new ComboBoxItem { Content = profile.Name, Tag = profile.Id }); profileSelect.ItemsSource = null; profileSelect.ItemsSource = profileItems; profileSelect.SelectedItem = profileItems.Last();
        };
        profileActions.Children.Add(activate); profileActions.Children.Add(create); panel.Children.Add(profileActions);
        panel.Children.Add(Heading("Updates", 18, new(0, 22, 0, 4)));
        panel.Children.Add(Secondary("Forge checks the official GitHub Core release channel. Updates are downloaded only with your approval, SHA-256 verified, and applied without touching portable data."));
        var updateActions = new StackPanel { Orientation = Orientation.Horizontal };
        var refresh = Button("Reload plugins"); refresh.HorizontalAlignment = HorizontalAlignment.Left; refresh.Click += async (_, _) => await RefreshAsync(); updateActions.Children.Add(refresh);
        var checkCore = Button("Check Core update");
        checkCore.Click += async (_, _) =>
        {
            checkCore.IsEnabled = false;
            try
            {
                using var source = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "update-source.json")));
                var repository = source.RootElement.GetProperty("repository").GetString() ?? "";
                checkCore.Content = "Checking…";
                var release = await _updates.CheckAsync(repository);
                if (release is null) { await ShowNoticeAsync("Core updates", $"Forge Tools {CoreUpdateService.CurrentVersion.ToString(3)} is up to date."); return; }
                var notes = CoreUpdateService.GetReleaseSynopsis(release.ReleaseNotes);
                if (!await ConfirmAsync("Core update available", $"Forge Tools {release.Version} is available.\n\n{notes}\n\nDownload, verify, install, and restart now? Your portable data will be preserved and the current application files will be kept for rollback.", "Update & Restart")) return;
                checkCore.Content = "Downloading…";
                StatusText.Text = $"Downloading and verifying Forge Tools {release.Version}…";
                var package = await _updates.DownloadAndStageAsync(release);
                checkCore.Content = "Restarting…";
                StatusText.Text = "Update verified. Restarting Forge Tools…";
                _updates.ApplyWithUpdater(package);
                Close();
            }
            catch (Exception ex) { await ShowNoticeAsync("Update check failed", ex.Message); }
            finally { checkCore.IsEnabled = true; checkCore.Content = "Check Core update"; }
        };
        updateActions.Children.Add(checkCore); panel.Children.Add(updateActions);
        panel.Children.Add(Heading("Diagnostics", 18, new(0, 22, 0, 4)));
        panel.Children.Add(Secondary("Create a sanitized support bundle containing versions, plugin manifests, and recent logs. Settings and credentials are excluded."));
        var diagnostics = Button("Create diagnostics bundle"); diagnostics.HorizontalAlignment = HorizontalAlignment.Left;
        diagnostics.Click += async (_, _) => { try { var path = _diagnostics.CreateBundle(); await ShowNoticeAsync("Diagnostics ready", $"Saved locally to:\n{path}\n\nReview it before sharing."); } catch (Exception ex) { await ShowNoticeAsync("Diagnostics failed", ex.Message); } };
        panel.Children.Add(diagnostics);
        panel.Children.Add(Heading("About", 18, new(0, 22, 0, 4)));
        panel.Children.Add(Secondary($"Forge Tools {typeof(MainWindow).Assembly.GetName().Version}\nAvalonia 12 · .NET {Environment.Version}\nPlugin API 1–2"));
        AddTab("Settings", panel);
    }

    private async Task OpenCompanionWebsiteAsync(Uri website)
    {
        try
        {
            if (!await Launcher.LaunchUriAsync(website))
                await ShowNoticeAsync("Unable to open website", website.AbsoluteUri);
        }
        catch (Exception ex) { await ShowNoticeAsync("Unable to open website", ex.Message); }
    }

    private void AddTab(string title, Control content) => _tabs.Add(new TabItem { Header = title, Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto } });
    private static StackPanel NewPanel() => new() { Margin = new(22), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
    private static TextBlock Heading(string text, double size, Thickness? margin = null) => new() { Text = text, FontSize = size, FontWeight = FontWeight.Bold, Margin = margin ?? new(0, 0, 0, 8) };
    private static TextBlock Secondary(string text) => new() { Text = text, Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 14) };
    private static Border Card(Control content) => new() { Background = PanelBrush, Padding = new(14), Margin = new(0, 0, 0, 8), CornerRadius = new(5), Child = content };
    private static Border ConnectionCard(string title, string description, Control body) { var stack = new StackPanel(); stack.Children.Add(Heading(title, 21)); stack.Children.Add(Secondary(description)); stack.Children.Add(body); return Card(stack); }
    private static Button Button(string text) => new() { Content = text };
    private static TextBlock Status(string text) => new() { Text = text, Foreground = Brushes.Goldenrod, VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 0, 0) };
    private static TextBox Field(Panel panel, string label, string value) { panel.Children.Add(new TextBlock { Text = label }); var field = new TextBox { Text = value }; panel.Children.Add(field); return field; }

    private void AddControl(Panel panel, Dictionary<string, Control> fields, Dictionary<string, JsonElement> settings, UiControl spec, string pluginId)
    {
        panel.Children.Add(new TextBlock { Text = spec.Label, FontWeight = FontWeight.Medium });
        Control field;
        if (spec.Type.Equals("process-category-mappings", StringComparison.OrdinalIgnoreCase))
        {
            settings.TryGetValue(spec.Key, out var saved);
            string? optionsSource = null;
            if (!string.IsNullOrWhiteSpace(spec.OptionsSource))
            {
                var pluginData = Path.GetFullPath(Path.Combine(_plugins.SettingsDirectory, "plugin-data", pluginId));
                var candidate = Path.GetFullPath(Path.Combine(pluginData, spec.OptionsSource));
                if (candidate.StartsWith(pluginData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) optionsSource = candidate;
            }
            var editor = new ProcessCategoryMappingEditor(_twitch, _events, saved.ValueKind == JsonValueKind.Undefined ? null : saved, optionsSource, message => StatusText.Text = message);
            editor.Changed += (_, _) => SavePlugin(pluginId);
            field = editor;
        }
        else if (spec.Type.Equals("capture-switch-mappings", StringComparison.OrdinalIgnoreCase))
        {
            settings.TryGetValue(spec.Key, out var saved);
            string? optionsSource = null;
            if (!string.IsNullOrWhiteSpace(spec.OptionsSource))
            {
                var pluginData = Path.GetFullPath(Path.Combine(_plugins.SettingsDirectory, "plugin-data", pluginId));
                var candidate = Path.GetFullPath(Path.Combine(pluginData, spec.OptionsSource));
                if (candidate.StartsWith(pluginData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) optionsSource = candidate;
            }
            var editor = new CaptureSwitchMappingEditor(_twitch, _obs, _events, saved.ValueKind == JsonValueKind.Undefined ? null : saved, optionsSource, message => StatusText.Text = message);
            editor.Changed += (_, _) => SavePlugin(pluginId);
            field = editor;
        }
        else if (spec.Type.Equals("timed-announcement-rules", StringComparison.OrdinalIgnoreCase))
        {
            settings.TryGetValue(spec.Key, out var saved);
            string? statusPath = null;
            if (!string.IsNullOrWhiteSpace(spec.OptionsSource))
            {
                var pluginData = Path.GetFullPath(Path.Combine(_plugins.SettingsDirectory, "plugin-data", pluginId));
                var candidate = Path.GetFullPath(Path.Combine(pluginData, spec.OptionsSource));
                if (candidate.StartsWith(pluginData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) statusPath = candidate;
            }
            var editor = new TimedAnnouncementRuleEditor(_events, saved.ValueKind == JsonValueKind.Undefined ? null : saved, statusPath, message => StatusText.Text = message);
            editor.Changed += (_, _) => SavePlugin(pluginId);
            field = editor;
        }
        else if (spec.Type.Equals("chat-commands", StringComparison.OrdinalIgnoreCase))
        {
            settings.TryGetValue(spec.Key, out var saved);
            var editor = new ChatCommandEditor(saved.ValueKind == JsonValueKind.Undefined ? null : saved, FindChatCommandOwner, message => StatusText.Text = message);
            editor.Changed += async (_, _) =>
            {
                SavePlugin(pluginId);
                try { await _events.PublishAsync(new ChatCommandsChanged(DateTimeOffset.UtcNow)); }
                catch (Exception ex) { StatusText.Text = "Commands were saved but could not be applied: " + ex.GetBaseException().Message; }
            };
            field = editor;
        }
        else if (spec.Type.Equals("obs-scene-source", StringComparison.OrdinalIgnoreCase))
        {
            settings.TryGetValue(spec.Key, out var saved);
            var picker = new ObsSceneSourcePicker(_obs, saved.ValueKind == JsonValueKind.Undefined ? null : saved, message => StatusText.Text = message);
            picker.Changed += (_, _) => SavePlugin(pluginId);
            field = picker;
        }
        else if (spec.Type.Equals("recap-preview", StringComparison.OrdinalIgnoreCase))
        {
            string? statusPath = null;
            if (!string.IsNullOrWhiteSpace(spec.OptionsSource))
            {
                var pluginData = Path.GetFullPath(Path.Combine(_plugins.SettingsDirectory, "plugin-data", pluginId));
                var candidate = Path.GetFullPath(Path.Combine(pluginData, spec.OptionsSource));
                if (candidate.StartsWith(pluginData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) statusPath = candidate;
            }
            field = new RecapPreviewControl(statusPath, message => StatusText.Text = message);
        }
        else if (spec.Type.Equals("recap-category-order", StringComparison.OrdinalIgnoreCase))
        {
            settings.TryGetValue(spec.Key, out var saved);
            var editor = new RecapCategoryOrderEditor(saved.ValueKind == JsonValueKind.Undefined ? null : saved);
            editor.Changed += (_, _) => SavePlugin(pluginId);
            field = editor;
        }
        else if (spec.Type.Equals("announcement-test-buttons", StringComparison.OrdinalIgnoreCase))
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 7, 0, 14) };
            foreach (var item in new[] { ("Test warning", "ad-warning"), ("Test ad start", "ad-start"), ("Test ad end", "ad-end") })
            {
                var button = Button(item.Item1);
                button.Click += async (_, _) => { try { await _events.PublishAsync(new TimedAnnouncementTestRequested(item.Item2)); StatusText.Text = item.Item1 + " sent"; } catch (Exception ex) { StatusText.Text = "Test failed: " + ex.GetBaseException().Message; } };
                actions.Children.Add(button);
            }
            field = actions;
        }
        else if (spec.Type.Equals("automation-bindings", StringComparison.OrdinalIgnoreCase)) field = new AutomationBindingEditor(_automation, pluginId, spec.OptionsSource, message => StatusText.Text = message);
        else if (spec.Type.Equals("twitch-rewards", StringComparison.OrdinalIgnoreCase)) field = new TwitchRewardEditor(new TwitchConnectionView(_twitch), _events, message => StatusText.Text = message);
        else if (spec.Type.Equals("credential", StringComparison.OrdinalIgnoreCase)) field = new PluginSecretBox(pluginId, spec.Key) { Text = _credentials.Load(pluginId + "." + spec.Key) ?? "", PasswordChar = '●', PlaceholderText = spec.Description };
        else if (spec.Type.Equals("toggle", StringComparison.OrdinalIgnoreCase)) field = new CheckBox { Content = spec.Description ?? "Enabled", IsChecked = ReadBool(settings, spec.Key, spec.Default), Margin = new(0, 7, 0, 14) };
        else if (spec.Type.Equals("select", StringComparison.OrdinalIgnoreCase))
        {
            var selected = ReadString(settings, spec.Key, spec.Default);
            var combo = new ComboBox();
            var items = spec.Options.Select(x => new ComboBoxItem { Content = x.Label, Tag = x.Value }).ToList(); combo.ItemsSource = items; combo.SelectedItem = items.FirstOrDefault(x => Equals(x.Tag, selected)); field = combo;
        }
        else if (spec.Type.Equals("multiline", StringComparison.OrdinalIgnoreCase)) field = new TextBox { Text = ReadString(settings, spec.Key, spec.Default), AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 140 };
        else field = new TextBox { Text = ReadString(settings, spec.Key, spec.Default) };
        fields[spec.Key] = field; panel.Children.Add(field);
        if (field is TextBox text) text.LostFocus += (_, _) => SavePlugin(pluginId);
        else if (field is CheckBox check) check.IsCheckedChanged += (_, _) => SavePlugin(pluginId);
        else if (field is ComboBox combo) combo.SelectionChanged += (_, _) => SavePlugin(pluginId);
    }

    private string? FindChatCommandOwner(string command)
    {
        var installed = _plugins.Discover().Select(plugin => plugin.Manifest.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ChatCommandConflicts.FindOwner(command, id => installed.Contains(id) && _plugins.IsEnabled(id), _plugins.LoadSettings);
    }

    private void SavePlugin(string pluginId)
    {
        var values = _fields[pluginId].Where(pair => pair.Value is not AutomationBindingEditor and not PluginSecretBox).ToDictionary(pair => pair.Key, pair => pair.Value switch { TextBox text => (object?)text.Text, CheckBox check => check.IsChecked ?? false, ComboBox { SelectedItem: ComboBoxItem item } => item.Tag, ProcessCategoryMappingEditor editor => editor.Mappings, CaptureSwitchMappingEditor editor => editor.Mappings, TimedAnnouncementRuleEditor editor => editor.Rules, ChatCommandEditor editor => editor.Commands, ObsSceneSourcePicker picker => picker.Selection, RecapCategoryOrderEditor editor => editor.Order, _ => null });
        _plugins.SaveSettings(pluginId, values);
        foreach (var secret in _fields[pluginId].Values.OfType<PluginSecretBox>()) { if (string.IsNullOrEmpty(secret.Text)) _credentials.Delete(secret.PluginId + "." + secret.SecretKey); else _credentials.Save(secret.PluginId + "." + secret.SecretKey, secret.Text); }
        foreach (var preview in _fields[pluginId].Values.OfType<RecapPreviewControl>()) _ = preview.RefreshSoonAsync();
        StatusText.Text = "Settings saved";
    }

    private sealed class PluginSecretBox(string pluginId, string secretKey) : TextBox { public string PluginId { get; } = pluginId; public string SecretKey { get; } = secretKey; }

    private async Task ExportPluginSettingsAsync(InstalledPlugin plugin)
    {
        try
        {
            SavePlugin(plugin.Manifest.Id);
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Export {plugin.Manifest.Name} settings",
                SuggestedFileName = plugin.Manifest.Id + ".forge-settings.json",
                FileTypeChoices = [new FilePickerFileType("Forge plugin settings") { Patterns = ["*.forge-settings.json", "*.json"] }]
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            await JsonSerializer.SerializeAsync(stream, _plugins.CreateSettingsExport(plugin), new JsonSerializerOptions { WriteIndented = true });
            StatusText.Text = $"Exported {plugin.Manifest.Name} settings";
        }
        catch (Exception ex) { await ShowNoticeAsync("Settings export failed", ex.Message); }
    }

    private async Task ImportPluginSettingsAsync(InstalledPlugin plugin)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Import {plugin.Manifest.Name} settings",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Forge plugin settings") { Patterns = ["*.forge-settings.json", "*.json"] }]
            });
            var file = files.FirstOrDefault();
            if (file is null) return;
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream);
            var package = PluginManager.ReadSettingsExport(await reader.ReadToEndAsync());
            if (!string.Equals(package.PluginId, plugin.Manifest.Id, StringComparison.Ordinal))
                throw new InvalidDataException($"These settings belong to {package.PluginId}, not {plugin.Manifest.Id}.");

            var imported = package.Settings;
            if (plugin.Manifest.Id == "tools.forge.capture-switcher")
            {
                imported = await RemapCaptureImportAsync(imported);
                if (imported.Count == 0) return;
            }

            var mode = await ChooseImportModeAsync(plugin.Manifest.Name);
            if (mode is null) return;
            if (mode == "merge")
            {
                var merged = _plugins.LoadSettings(plugin.Manifest.Id);
                foreach (var pair in imported) merged[pair.Key] = pair.Value;
                imported = merged;
            }
            _plugins.SaveSettings(plugin.Manifest.Id, imported);
            await RefreshAsync();
            StatusText.Text = $"Imported {plugin.Manifest.Name} settings";
        }
        catch (Exception ex) { await ShowNoticeAsync("Settings import failed", ex.Message); }
    }

    private async Task<string?> ChooseImportModeAsync(string pluginName)
    {
        string? result = null;
        var replace = Button("Replace existing");
        var merge = Button("Merge");
        var cancel = Button("Cancel");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { replace, merge, cancel } };
        var dialog = new Window { Title = "Import settings", Width = 480, SizeToContent = SizeToContent.Height, CanResize = false, Content = new StackPanel { Margin = new(22), Children = { new TextBlock { Text = $"How should imported {pluginName} settings be applied?", TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 14) }, actions } } };
        replace.Click += (_, _) => { result = "replace"; dialog.Close(); };
        merge.Click += (_, _) => { result = "merge"; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
        return result;
    }

    private async Task<Dictionary<string, JsonElement>> RemapCaptureImportAsync(Dictionary<string, JsonElement> imported)
    {
        if (!imported.TryGetValue("mappingEntries", out var entries) || entries.ValueKind != JsonValueKind.Array) return imported;
        var mappings = entries.Deserialize<List<CaptureSwitchMapping>>() ?? [];
        var oldVideo = mappings.Select(item => item.VideoInput).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
        var oldAudio = mappings.Select(item => item.AudioInput).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
        var keep = new CheckBox { Content = "Keep the source names from the export", IsChecked = false };
        var video = new TextBox { Text = oldVideo, PlaceholderText = "OBS Game Capture source name" };
        var skipVideo = new CheckBox { Content = "Skip Game Capture sources", IsChecked = false };
        var audio = new TextBox { Text = oldAudio, PlaceholderText = "OBS Application Audio Capture source name" };
        var skipAudio = new CheckBox { Content = "Skip Application Audio Capture sources", IsChecked = false };
        var apply = Button("Continue import");
        var cancel = Button("Cancel");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { apply, cancel } };
        var accepted = false;
        var dialog = new Window
        {
            Title = "Match OBS source names", Width = 520, SizeToContent = SizeToContent.Height, CanResize = false,
            Content = new StackPanel { Margin = new(22), Spacing = 8, Children = { new TextBlock { Text = "Enter the OBS source names on this computer. Each imported capture rule will be updated to use them.", TextWrapping = TextWrapping.Wrap }, keep, new TextBlock { Text = "Game Capture source" }, video, skipVideo, new TextBlock { Text = "Application Audio Capture source" }, audio, skipAudio, actions } }
        };
        apply.Click += (_, _) => { accepted = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
        if (!accepted) return [];
        if (keep.IsChecked != true)
        {
            mappings = mappings.Select(item => item with
            {
                VideoInput = skipVideo.IsChecked == true ? null : string.IsNullOrWhiteSpace(video.Text) ? null : video.Text.Trim(),
                AudioInput = skipAudio.IsChecked == true ? null : string.IsNullOrWhiteSpace(audio.Text) ? null : audio.Text.Trim()
            }).ToList();
            imported["mappingEntries"] = JsonSerializer.SerializeToElement(mappings);
        }
        return imported;
    }

    private async Task ShowNoticeAsync(string title, string message)
    {
        var close = Button("OK");
        var dialog = new Window { Title = title, Width = 480, SizeToContent = SizeToContent.Height, CanResize = false, Content = new StackPanel { Margin = new(22), Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 16) }, close } } };
        close.Click += (_, _) => dialog.Close(); await dialog.ShowDialog(this);
    }

    private async Task<string?> PromptAsync(string title, string label)
    {
        var input = new TextBox(); var save = Button("Create"); var cancel = Button("Cancel"); string? result = null;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal }; buttons.Children.Add(save); buttons.Children.Add(cancel);
        var dialog = new Window { Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false, Content = new StackPanel { Margin = new(22), Children = { new TextBlock { Text = label }, input, buttons } } };
        save.Click += (_, _) => { result = input.Text; dialog.Close(); }; cancel.Click += (_, _) => dialog.Close(); await dialog.ShowDialog(this); return result;
    }

    private async Task<bool> ConfirmAsync(string title, string message, string confirmText)
    {
        var yes = Button(confirmText); var no = Button("Cancel"); var result = false;
        var actions = new StackPanel { Orientation = Orientation.Horizontal }; actions.Children.Add(yes); actions.Children.Add(no);
        var dialog = new Window { Title = title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false, Content = new StackPanel { Margin = new(22), Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 14) }, actions } } };
        yes.Click += (_, _) => { result = true; dialog.Close(); }; no.Click += (_, _) => dialog.Close(); await dialog.ShowDialog(this); return result;
    }

    private static string ReadString(Dictionary<string, JsonElement> settings, string key, object? fallback) => settings.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : fallback is JsonElement j && j.ValueKind == JsonValueKind.String ? j.GetString() ?? "" : fallback?.ToString() ?? "";
    private static bool ReadBool(Dictionary<string, JsonElement> settings, string key, object? fallback) => settings.TryGetValue(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback is JsonElement j && j.ValueKind is JsonValueKind.True or JsonValueKind.False ? j.GetBoolean() : fallback is bool b && b;
}
