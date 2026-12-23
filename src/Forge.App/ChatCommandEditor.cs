using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System.Text.Json;

namespace Forge.App;

internal sealed class ChatCommandValue
{
    // Automations are linked to this ID, so renaming a command keeps them.
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Reply { get; set; } = "";
    public string Access { get; set; } = "everyone";
    public int CooldownSeconds { get; set; } = 10;
}

internal sealed class ChatCommandEditor : StackPanel
{
    private static readonly (string Label, string Value)[] AccessOptions = [("Everyone", "everyone"), ("Moderators and you", "moderators"), ("Only you", "broadcaster")];
    private readonly Func<string, string?> _findOwner;
    private readonly Action<string> _status;
    private readonly StackPanel _cards = new();
    private readonly List<Action> _refreshCards = [];

    public List<ChatCommandValue> Commands { get; } = [];
    public event EventHandler? Changed;

    public ChatCommandEditor(JsonElement? saved, Func<string, string?> findOwner, Action<string> status)
    {
        _findOwner = findOwner; _status = status; Spacing = 8; Margin = new(0, 7, 0, 14);
        if (saved is { ValueKind: JsonValueKind.Array }) try { Commands.AddRange(saved.Value.Deserialize<List<ChatCommandValue>>() ?? []); } catch { }
        var add = new Button { Content = "Add command", HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += (_, _) => { var command = new ChatCommandValue(); Commands.Add(command); Render(command); Notify("Added a command. Give it a name to start using it"); };
        Children.Add(add); Children.Add(_cards);
        Render();
    }

    private void Render(ChatCommandValue? open = null)
    {
        _cards.Children.Clear(); _refreshCards.Clear();
        foreach (var command in Commands.ToList()) _cards.Children.Add(BuildCard(command, command == open || Commands.Count == 1));
        if (Commands.Count == 0) _cards.Children.Add(new TextBlock { Text = "No commands yet.", Foreground = Brushes.LightGray });
        RefreshCards();
    }

    private Expander BuildCard(ChatCommandValue command, bool expanded)
    {
        var header = new TextBlock { FontWeight = FontWeight.Bold, FontSize = 17 };
        var warning = new TextBlock { Foreground = Brushes.Goldenrod, TextWrapping = TextWrapping.Wrap };
        var enabled = new CheckBox { Content = "Enabled", IsChecked = command.Enabled };
        enabled.IsCheckedChanged += (_, _) => { command.Enabled = enabled.IsChecked == true; Notify(); };

        var name = new TextBox { Text = command.Name, PlaceholderText = "For example !discord" };
        name.LostFocus += (_, _) => { var value = NormalizeName(name.Text); name.Text = value; if (value == command.Name) return; command.Name = value; Notify(); };
        var reply = new TextBox { Text = command.Reply, PlaceholderText = "For example: Join the Discord, {user}! https://discord.gg/…", TextWrapping = TextWrapping.Wrap, MaxLength = 500, MinHeight = 60 };
        reply.LostFocus += (_, _) => { var value = reply.Text?.Trim() ?? ""; if (value == command.Reply) return; command.Reply = value; Notify(); };

        var items = AccessOptions.Select(option => new ComboBoxItem { Content = option.Label, Tag = option.Value }).ToList();
        var access = new ComboBox { ItemsSource = items, SelectedItem = items.FirstOrDefault(item => Equals(item.Tag, command.Access)) ?? items[1], MinWidth = 220 };
        access.SelectionChanged += (_, _) => { if (access.SelectedItem is ComboBoxItem { Tag: string value }) command.Access = value; Notify(); };
        var cooldown = new NumericUpDown { Minimum = 0, Maximum = 86400, Value = Math.Clamp(command.CooldownSeconds, 0, 86400), FormatString = "0", MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        cooldown.ValueChanged += (_, _) => { command.CooldownSeconds = (int)(cooldown.Value ?? 0); Notify(); };
        var remove = new Button { Content = "Remove" };
        remove.Click += (_, _) => { Commands.Remove(command); Render(); Notify($"Removed {DisplayName(command)}"); };

        var body = new StackPanel { Spacing = 6, Margin = new(0, 4, 0, 8), Children = { enabled } };
        Add(body, "Command", name); body.Children.Add(warning);
        Add(body, "Reply (leave empty if it should only start an automation)", reply);
        Add(body, "Who can use it", access);
        Add(body, "Seconds before anyone can use it again, including you", cooldown);
        body.Children.Add(remove);

        _refreshCards.Add(() =>
        {
            header.Text = DisplayName(command) + (command.Enabled ? "" : " (off)");
            warning.Text = Warning(command); warning.IsVisible = warning.Text.Length > 0;
        });
        return new Expander { Header = header, Content = body, IsExpanded = expanded, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brush.Parse("#191C22"), Padding = new(12), Margin = new(0, 4, 0, 4) };
    }

    private string Warning(ChatCommandValue command)
    {
        if (command.Name.Length == 0) return "";
        if (Commands.TakeWhile(item => item != command).Any(item => item.Enabled && item.Name.Equals(command.Name, StringComparison.OrdinalIgnoreCase)))
            return $"You already have a {command.Name} command above, so this one won't run. Give it another name.";
        return _findOwner(command.Name) is { } owner ? $"{owner} already uses {command.Name}, so both would answer. Give this one another name." : "";
    }

    private void RefreshCards() { foreach (var refresh in _refreshCards) refresh(); }
    private void Notify(string? message = null) { RefreshCards(); Changed?.Invoke(this, EventArgs.Empty); if (message is not null) _status(message); }
    private static void Add(Panel panel, string label, Control control) { panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.Medium }); panel.Children.Add(control); }
    private static string DisplayName(ChatCommandValue command) => command.Name.Length == 0 ? "New command" : command.Name;
    private static string NormalizeName(string? value)
    {
        var name = (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.TrimStart('!') ?? "";
        return name.Length == 0 ? "" : "!" + name;
    }
}
