using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System.Text.Json;

namespace Forge.App;

public sealed record CompanionTool(string Name, string Description, Uri Website, string Relationship, string IconGeometry);

// Curated, bundled metadata only. Nothing is fetched from partner sites.
public static class CompanionToolCatalog
{
    private const string CalendarIcon = "M 3,5 L 21,5 21,22 3,22 Z M 5,7 L 5,10 19,10 19,7 Z M 5,12 L 5,20 19,20 19,12 Z M 7,2 L 9,2 9,5 7,5 Z M 15,2 L 17,2 17,5 15,5 Z";
    public static IReadOnlyList<CompanionTool> Tools { get; } = Array.AsReadOnly(new[]
    {
        new CompanionTool("Schedule Hat", "Plan your streaming schedule.", new Uri("https://schedulehat.xwhitehat.dev/"), "Community partner", CalendarIcon)
    });
}

// Stored beside profiles rather than inside one, so hiding recommendations applies everywhere.
public sealed class CompanionPreferences(string dataDirectory)
{
    private readonly string _path = Path.Combine(dataDirectory, "companion-tools.json");

    public bool Load()
    {
        if (!File.Exists(_path)) return true;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("showRecommendations", out var value) &&
                value.ValueKind == JsonValueKind.True;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (JsonException) { return false; }
    }

    public void Save(bool enabled)
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new { showRecommendations = enabled }));
            File.Move(temp, _path, true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}

// Use the available content width (not the window size) to preserve the normal
// left-aligned Home layout even with a scrollbar, different DPI, or extra tabs.
public sealed class CompanionHomeLayout : Panel
{
    private const double MainMaxWidth = 760;
    private const double SidebarWidth = 240;
    private const double Gap = 20;
    private const double SidebarThreshold = 960;
    private readonly Control _main;
    private readonly Control _companions;

    public CompanionHomeLayout(Control main, Control companions)
    {
        _main = main;
        _companions = companions;
        Children.Add(main);
        Children.Add(companions);
    }

    public void SetRecommendationsVisible(bool visible)
    {
        _companions.IsVisible = visible;
        InvalidateMeasure();
    }

    private (bool Wide, double MainWidth) GetLayout(double availableWidth)
    {
        var width = double.IsFinite(availableWidth) ? availableWidth : MainMaxWidth + Gap + SidebarWidth;
        var wide = _companions.IsVisible && width >= SidebarThreshold;
        return (wide, Math.Min(MainMaxWidth, Math.Max(0, width - (wide ? Gap + SidebarWidth : 0))));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (wide, mainWidth) = GetLayout(availableSize.Width);
        _main.Measure(new Size(mainWidth, double.PositiveInfinity));
        if (!_companions.IsVisible) return new Size(mainWidth, _main.DesiredSize.Height);

        _companions.Measure(new Size(wide ? SidebarWidth : mainWidth, double.PositiveInfinity));
        return new Size(wide ? mainWidth + Gap + SidebarWidth : mainWidth,
            wide ? Math.Max(_main.DesiredSize.Height, _companions.DesiredSize.Height)
                 : _main.DesiredSize.Height + Gap + _companions.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (wide, mainWidth) = GetLayout(finalSize.Width);
        _main.Arrange(new Rect(0, 0, mainWidth, _main.DesiredSize.Height));
        if (_companions.IsVisible)
            _companions.Arrange(new Rect(wide ? mainWidth + Gap : 0,
                wide ? 0 : _main.DesiredSize.Height + Gap,
                wide ? SidebarWidth : mainWidth, _companions.DesiredSize.Height));
        return finalSize;
    }
}

public static class CompanionToolsView
{
    private static readonly IBrush PanelBrush = Brush.Parse("#191C22");
    private static readonly IBrush MutedBrush = Brush.Parse("#A8ADB7");
    private static readonly IBrush AccentBrush = Brush.Parse("#F06432");

    public static StackPanel Create(bool library, Func<Uri, Task> openWebsite)
    {
        var section = new StackPanel { Spacing = 8 };
        if (library)
        {
            section.Margin = new Thickness(0, 24, 0, 0);
            section.Children.Add(new Border { Height = 1, Background = Brush.Parse("#292D35"), Margin = new Thickness(0, 0, 0, 6) });
        }
        section.Children.Add(new TextBlock
        {
            Text = "Companion tools", FontSize = library ? 20 : 15, FontWeight = FontWeight.SemiBold,
            Foreground = library ? Brushes.WhiteSmoke : MutedBrush
        });
        if (library)
            section.Children.Add(new TextBlock
            {
                Text = "Recommended external tools for your streaming setup.",
                Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            });

        foreach (var tool in CompanionToolCatalog.Tools)
        {
            var icon = new PathIcon
            {
                Data = Geometry.Parse(tool.IconGeometry),
                Width = 22, Height = 22, Foreground = MutedBrush,
                VerticalAlignment = VerticalAlignment.Top
            };
            // Use a visibly secondary link, not Forge's solid orange Install button.
            var link = new Button
            {
                Content = "Visit website ↗", Foreground = AccentBrush, Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), Padding = new Thickness(0, 4),
                Margin = new Thickness(0), FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(link, tool.Website.AbsoluteUri);
            link.Click += async (_, _) => await openWebsite(tool.Website);

            var name = new TextBlock { Text = tool.Name, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
            var description = new TextBlock { Text = tool.Description, Foreground = MutedBrush, FontSize = 13, TextWrapping = TextWrapping.Wrap };
            var relationship = new TextBlock
            {
                Text = library ? tool.Relationship + " · External tool" : tool.Relationship,
                Foreground = MutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap
            };
            Control body;
            if (library)
            {
                var text = new StackPanel { Spacing = 4, Children = { name, description, relationship } };
                var row = new Grid { ColumnDefinitions = new("Auto,*,Auto") };
                text.Margin = new Thickness(12, 0, 12, 0);
                Grid.SetColumn(text, 1); Grid.SetColumn(link, 2);
                row.Children.Add(icon); row.Children.Add(text); row.Children.Add(link);
                body = row;
            }
            else
            {
                var heading = new Grid { ColumnDefinitions = new("Auto,*") };
                name.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(name, 1);
                heading.Children.Add(icon); heading.Children.Add(name);
                body = new StackPanel { Spacing = 8, Children = { heading, description, link, relationship } };
            }
            section.Children.Add(new Border { Background = PanelBrush, Padding = new Thickness(14), CornerRadius = new CornerRadius(5), Child = body });
        }
        return section;
    }
}
