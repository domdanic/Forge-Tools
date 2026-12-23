using System.Collections;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.ChatGames;
using Forge.PluginSdk;

internal static class Program
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static object Call(object o, string name, params object[] args) => o.GetType().GetMethod(name, Private)!.Invoke(o, args)!;
    static T Field<T>(object o, string name) => (T)o.GetType().GetField(name, Private)!.GetValue(o)!;
    static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    static IList Items(ComboBox c) => ((IEnumerable<ComboBoxItem>)c.ItemsSource!).ToList();
    static object Property(object o, string name) => o.GetType().GetProperty(name)!.GetValue(o)!;
    static void ClickEdit(object editor)
    {
        var control = (Control)editor;
        var scroll = new ScrollViewer { Content = control };
        var window = new Window { Width = 1100, Height = 250, Content = scroll };
        window.Show();
        window.UpdateLayout();
        scroll.Offset = new Vector(0, scroll.Extent.Height);
        window.UpdateLayout();
        var before = scroll.Offset.Y;
        var button = control.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Edit"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Check(before > 0 && scroll.Offset.Y < before, "Edit did not bring the form back into view");
        window.Close();
    }

    [STAThread]
    static void Main()
    {
        // The updater checks launch copies of this program in place of Forge.
        if (UpdaterChecks.IsStandIn) UpdaterChecks.StandIn();
        else RunChecks();
    }

    static void RunChecks()
    {
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
        Application.Current!.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        Task.Run(ObsReconnectChecks.RunAsync).GetAwaiter().GetResult();
        Task.Run(UpdaterChecks.RunAsync).GetAwaiter().GetResult();
        Task.Run(CredentialChecks.RunAsync).GetAwaiter().GetResult();
        Task.Run(ChatCommandChecks.RunAsync).GetAwaiter().GetResult();
        ChatCommandChecks.Editor();
        Task.Run(AdNoticeChecks.RunAsync).GetAwaiter().GetResult();
        Decks();
        Hands();
        Naturals();
        Editors();
        CompanionTools();
        Console.WriteLine("PASS: deck depletion, dealer continuity, hand payouts and returned ties, two-card blackjacks, face-card labels, saved-rule edits and source choices, companion tool layouts, links and global preferences.");
    }

    static void Decks()
    {
        var type = typeof(ChatGamesPlugin).Assembly.GetType("Forge.ChatGames.BlackjackDeck")!;
        var draw = type.GetMethod("Draw")!;
        for (var round = 0; round < 1000; round++)
        {
            var deck = Activator.CreateInstance(type)!;
            var counts = new int[14];
            for (var n = 0; n < 52; n++)
            {
                var rank = (int)draw.Invoke(deck, null)!;
                Check(rank is >= 1 and <= 13 && ++counts[rank] <= 4, "Rank dealt more than four times");
            }
            Check(counts.Skip(1).All(n => n == 4), "Deck must contain four of every rank");
            try { draw.Invoke(deck, null); throw new Exception("Empty deck silently refilled"); }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
        }
    }

    static string Label(int rank) => rank switch { 1 => "A", 11 => "J", 12 => "Q", 13 => "K", _ => rank.ToString() };
    static int HandScore(List<int> cards)
    {
        var score = cards.Sum(card => card == 1 ? 11 : Math.Min(card, 10));
        for (var aces = cards.Count(card => card == 1); score > 21 && aces > 0; aces--) score -= 10;
        return score;
    }
    static void Hands()
    {
        var plugin = new ChatGamesPlugin();
        typeof(ChatGamesPlugin).GetField("_context", Private)!.SetValue(plugin, new Context());
        var active = Field<IDictionary>(plugin, "_blackjack");
        var seen = new HashSet<int>();
        var ties = 0;
        for (var round = 0; round < 2000; round++)
        {
            string id = round.ToString();
            string opening = (string)Call(plugin, "StartBlackjack", id, new[] { "!blackjack", "10" });
            if (!active.Contains(id)) continue; // Natural blackjack resolves immediately.
            var game = active[id]!;
            var dealer = (List<int>)Property(game, "Dealer");
            var original = dealer.ToArray();
            seen.Add(original[0]);
            Check(opening.Contains($"Dealer shows {Label(original[0])}."), "Opening card label mismatch");
            var result = (string)Call(plugin, "Hit", id);
            if (active.Contains(id)) result = (string)Call(plugin, "Stand", id);
            Check(dealer.Take(2).SequenceEqual(original), "Dealer's initial cards changed");
            Check(result.Contains("vs dealer " + string.Join(" ", dealer.Select(Label)) + " ("), "Final dealer display mismatch");
            var player = (List<int>)Property(game, "Player");
            Check(player.Concat(dealer).GroupBy(x => x).All(g => g.Count() <= 4), "Player and dealer did not share a deck");
            Check(!active.Contains(id), "Settled hand retained");
            // New players start with 100 points and bet 10.
            var yours = HandScore(player);
            var theirs = HandScore(dealer);
            var tied = yours == theirs && yours <= 21;
            var expected = tied ? 100L : yours <= 21 && (theirs > 21 || yours > theirs) ? 110L : 90L;
            var balance = (long)Property(Call(plugin, "GetPlayer", id, null!, null!), "Balance");
            Check(balance == expected, $"Expected {expected} points after {result} but found {balance}");
            Check(result.Contains("Your bet of 10 Sparks was returned.") == tied, "Only a tie should report a returned bet");
            if (tied) ties++;
        }
        Check(ties > 0, "No tied hand was exercised");
        Check(seen.Count == 13, "All upcard labels were not exercised");
    }

    static void Naturals()
    {
        var plugin = new ChatGamesPlugin();
        typeof(ChatGamesPlugin).GetField("_context", Private)!.SetValue(plugin, new Context());
        var gameType = typeof(ChatGamesPlugin).GetNestedType("BlackjackGame", BindingFlags.NonPublic)!;
        for (var round = 0; round < 500; round++)
        {
            // A dealer showing 11 often reaches 21 by drawing, which must never tie a two-card blackjack.
            Settle("win" + round, [5, 6], 125, "hit blackjack");
            Settle("tie" + round, [1, 13], 110, "tied the dealer");
        }

        void Settle(string id, int[] dealer, long expected, string outcome)
        {
            var game = Activator.CreateInstance(gameType)!;
            gameType.GetProperty("Bet")!.SetValue(game, 10L);
            ((List<int>)Property(game, "Player")).AddRange([1, 12]);
            ((List<int>)Property(game, "Dealer")).AddRange(dealer);
            // The bet is not deducted here, so the balance is the starting 100 plus the payout.
            var result = (string)Call(plugin, "ResolveBlackjack", id, game, true);
            var balance = (long)Property(Call(plugin, "GetPlayer", id, null!, null!), "Balance");
            Check(result.Contains(outcome) && balance == expected, $"Two-card blackjack: expected {outcome} and {expected} points, got {balance} after {result}");
        }
    }

    static void Editors()
    {
        var assembly = typeof(Forge.App.App).Assembly;
        var categoryType = assembly.GetType("Forge.App.ProcessCategoryMappingEditor")!;
        var saved = JsonSerializer.SerializeToElement(new[] { new { Process = "closed-game.exe", CategoryId = "1", CategoryName = "Game", ChatCommand = "!old", CommandAccess = "moderators" } });
        var editor = Activator.CreateInstance(categoryType, new object?[] { null, null, saved, null, (Action<string>)(_ => { }) })!;
        var mappings = (IList)Property(editor, "Mappings");
        ClickEdit(editor);
        Check(Property(Field<ComboBox>(editor, "_process").SelectedItem!, "Tag").Equals("closed-game.exe"), "Closed app lost during edit");
        Check(Field<Button>(editor, "_save").Content!.Equals("Save changes"), "Edit mode not indicated");
        Call(editor, "RefreshProcesses");
        Check(Field<ComboBox>(editor, "_process").SelectedItem is not null, "Refresh lost saved app");
        Field<TextBox>(editor, "_command").Text = "!new";
        var changed = 0;
        EventHandler handler = (_, _) => changed++;
        categoryType.GetEvent("Changed")!.AddEventHandler(editor, handler);
        Call(editor, "SaveMapping");
        Check(mappings.Count == 1 && Property(mappings[0]!, "ChatCommand").Equals("!new") && changed == 1, "Edited rule did not replace and persist");

        var captureType = assembly.GetType("Forge.App.CaptureSwitchMappingEditor")!;
        saved = JsonSerializer.SerializeToElement(new[] { new { CategoryId = "1", CategoryName = "Game", TargetProcess = "closed-game.exe", TargetWindow = "title:class:closed-game.exe", VideoInput = "Old video", AudioInput = "Audio" } });
        var capture = Activator.CreateInstance(captureType, new object?[] { null, null, null, saved, null, (Action<string>)(_ => { }) })!;
        var video = Field<ComboBox>(capture, "_videoInputs");
        var alternative = new ComboBoxItem { Content = "New video", Tag = "New video" };
        video.ItemsSource = new[] { alternative };
        mappings = (IList)Property(capture, "Mappings");
        ClickEdit(capture);
        Check(Items(video).Contains(alternative) && Items(video).Count == 3, "Edit discarded OBS choices or none option");
        Call(capture, "RefreshTargets");
        Check(Field<ComboBox>(capture, "_targets").SelectedItem is not null, "Saved capture target lost");
        video.SelectedItem = alternative;
        changed = 0;
        captureType.GetEvent("Changed")!.AddEventHandler(capture, handler);
        Call(capture, "SaveMapping");
        Check(mappings.Count == 1 && Property(mappings[0]!, "VideoInput").Equals("New video") && changed == 1, "Capture changes not saved");
        Check(Property(mappings[0]!, "TargetWindow").Equals("title:class:closed-game.exe"), "Saved window changed");
    }

    static void CompanionTools()
    {
        var temp = Path.Combine(Path.GetTempPath(), "forge-companion-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var preferences = new Forge.App.CompanionPreferences(temp);
            Check(preferences.Load(), "Recommendations should be visible by default");
            preferences.Save(false);
            Check(!new Forge.App.CompanionPreferences(temp).Load(), "Opt-out did not survive restart");
            preferences.Save(true);
            Check(new Forge.App.CompanionPreferences(temp).Load(), "Opt-in did not survive restart");
            File.WriteAllText(Path.Combine(temp, "companion-tools.json"), "{");
            Check(!preferences.Load(), "Invalid preferences should not silently enable recommendations");
        }
        finally { Directory.Delete(temp, true); }

        var main = new Border { Height = 100 };
        var companions = new Border { Height = 60 };
        var layout = new Forge.App.CompanionHomeLayout(main, companions);
        void Arrange(double width)
        {
            layout.Measure(new Size(width, double.PositiveInfinity));
            layout.Arrange(new Rect(0, 0, width, layout.DesiredSize.Height));
        }

        Arrange(1036);
        Check(companions.Bounds.X >= main.Bounds.Right && companions.Bounds.Y == 0 &&
            companions.Bounds.Right <= 1036 && main.Bounds.Width <= 760, "Wide Home layout should use a sidebar");
        Arrange(756);
        Check(companions.Bounds.X == 0 && companions.Bounds.Y >= main.Bounds.Bottom &&
            companions.Bounds.Right <= 756, "Narrow Home layout should stack recommendations");
        layout.SetRecommendationsVisible(false);
        Arrange(1036);
        Check(!companions.IsVisible && layout.DesiredSize.Height == 100 && main.Bounds.Width == 760, "Hidden recommendations should not consume layout space");
        layout.SetRecommendationsVisible(true);
        Arrange(1036);
        Check(companions.IsVisible && companions.Bounds.X >= main.Bounds.Right, "Sidebar should return when re-enabled");

        foreach (var library in new[] { false, true })
        {
            Uri? opened = null;
            var section = Forge.App.CompanionToolsView.Create(library, uri => { opened = uri; return Task.CompletedTask; });
            var window = new Window { Width = library ? 760 : 240, Height = 300, Content = section };
            window.Show();
            window.UpdateLayout();
            Check(opened is null, "A recommendation must not open a site automatically");
            var link = section.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Visit website ↗"));
            link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(opened?.AbsoluteUri == "https://schedulehat.xwhitehat.dev/", "Recommendation must use the exact direct Schedule Hat URL");
            window.Close();
        }
    }

    sealed class Context : IForgeContext
    {
        public string PluginId => "test";
        public string DataDirectory => "";
        public IReadOnlySet<string> GrantedPermissions => new HashSet<string>();
        public IPluginSettings Settings { get; } = new Settings();
        public IForgeEventBus Events => throw new NotSupportedException();
        public IForgeConnections Connections => throw new NotSupportedException();
        public IForgeAutomation Automation => throw new NotSupportedException();
        public IPluginSecrets Secrets => throw new NotSupportedException();
    }
    sealed class Settings : IPluginSettings
    {
        public T Get<T>(string key, T fallback) => fallback;
        public void Set<T>(string key, T value) => throw new NotSupportedException();
        public event EventHandler? Changed { add { } remove { } }
    }
}
