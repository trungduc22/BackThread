using System.Globalization;
using System.Text.Json;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace BackThread.App.Pages;

public sealed partial class StreamDeckPage : Page
{
    private sealed class DeckConfigDto
    {
        public int SchemaVersion { get; set; } = 1;
        public string ActiveProfileId { get; set; } = "media";
        public List<DeckProfileDto> Profiles { get; set; } = [];
    }

    private sealed class DeckProfileDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public int Columns { get; set; } = 4;
        public int Rows { get; set; } = 3;
        public List<DeckPageDto> Pages { get; set; } = [];
    }

    private sealed class DeckPageDto
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public List<DeckTileDto> Tiles { get; set; } = [];
    }

    private sealed class DeckTileDto
    {
        public string Id { get; set; } = "";
        public int Row { get; set; }
        public int Column { get; set; }
        public string Title { get; set; } = "";
        public string? Subtitle { get; set; }
        public string IconGlyph { get; set; } = "\uE768";
        public string? AccentHex { get; set; }
        public string ActionType { get; set; } = "media.toggle";
        public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Enabled { get; set; } = true;
    }

    private sealed record CatalogEntry(string ActionType, string Category, string DisplayName, string Description, string DefaultGlyph, string[] ParameterKeys);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly DaemonClient daemon;
    private readonly LocalizationService loc;
    private DeckConfigDto? config;
    private readonly List<CatalogEntry> catalog = [];
    private int selectedPageIndex;
    private bool bindingUi;
    private string? draggedTileId;

    public StreamDeckPage(DaemonClient daemon, LocalizationService loc)
    {
        this.daemon = daemon;
        this.loc = loc;
        InitializeComponent();
        ApplyLocalization();
        Loaded += async (_, _) => await LoadAsync();
    }

    private void ApplyLocalization()
    {
        PageTitleText.Text = loc.T("deck.title");
        PageSubtitleText.Text = loc.T("deck.subtitle");
        AddTileButton.Content = loc.T("deck.add_tile");
        NewProfileButton.Content = loc.T("deck.new_profile");
        NewPageButton.Content = loc.T("deck.new_page");
        PresetButton.Content = loc.T("deck.preset");
        ExportButton.Content = loc.T("deck.export");
        ImportButton.Content = loc.T("deck.import");
    }

    private async Task LoadAsync()
    {
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.DeckState);
            if (res.TryGetProperty("config", out var cfgEl))
                config = JsonSerializer.Deserialize<DeckConfigDto>(cfgEl.GetRawText(), Json);

            catalog.Clear();
            foreach (var item in res.Items("catalog"))
            {
                string[] paramKeys = item.Items("parameterKeys").Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
                catalog.Add(new CatalogEntry(
                    item.Str("actionType", ""),
                    item.Str("category", ""),
                    item.Str("displayName", ""),
                    item.Str("description", ""),
                    item.Str("defaultGlyph", "\uE768"),
                    paramKeys));
            }
            BindControls();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, loc.T("deck.title"), ex.Message);
        }
    }

    private DeckProfileDto? ActiveProfile =>
        config?.Profiles.FirstOrDefault(p => string.Equals(p.Id, config.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
        ?? config?.Profiles.FirstOrDefault();

    private DeckPageDto? ActivePage
    {
        get
        {
            var p = ActiveProfile;
            if (p is null || p.Pages.Count == 0) return null;
            selectedPageIndex = Math.Clamp(selectedPageIndex, 0, p.Pages.Count - 1);
            return p.Pages[selectedPageIndex];
        }
    }

    private void BindControls()
    {
        if (config is null) return;
        bindingUi = true;
        try
        {
            ProfileCombo.Items.Clear();
            foreach (var p in config.Profiles)
                ProfileCombo.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
            int pIdx = config.Profiles.FindIndex(p => string.Equals(p.Id, config.ActiveProfileId, StringComparison.OrdinalIgnoreCase));
            ProfileCombo.SelectedIndex = pIdx >= 0 ? pIdx : 0;

            var active = ActiveProfile;
            PageCombo.Items.Clear();
            if (active is not null)
            {
                for (int i = 0; i < active.Pages.Count; i++)
                    PageCombo.Items.Add(new ComboBoxItem { Content = active.Pages[i].Title, Tag = i });
                selectedPageIndex = Math.Clamp(selectedPageIndex, 0, Math.Max(0, active.Pages.Count - 1));
                PageCombo.SelectedIndex = selectedPageIndex;

                foreach (object item in LayoutCombo.Items)
                {
                    if (item is ComboBoxItem cbi && cbi.Tag is string tag && int.TryParse(tag, out int cols) && cols == active.Columns)
                    {
                        LayoutCombo.SelectedItem = cbi;
                        break;
                    }
                }
            }
        }
        finally
        {
            bindingUi = false;
        }
        RenderGrid();
    }

    private void RenderGrid()
    {
        TilesGrid.Children.Clear();
        TilesGrid.ColumnDefinitions.Clear();
        TilesGrid.RowDefinitions.Clear();

        var profile = ActiveProfile;
        var page = ActivePage;
        if (profile is null || page is null) return;

        int cols = Math.Clamp(profile.Columns, 3, 5);
        for (int c = 0; c < cols; c++)
            TilesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (page.Tiles.Count == 0)
        {
            TilesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var empty = new Border
            {
                Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
                Child = new TextBlock { Text = loc.T("deck.empty_page"), Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"] }
            };
            Grid.SetColumnSpan(empty, cols);
            TilesGrid.Children.Add(empty);
            return;
        }

        int rows = Math.Max(profile.Rows, (int)Math.Ceiling(page.Tiles.Count / (double)cols));
        for (int r = 0; r < rows; r++)
            TilesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < page.Tiles.Count; i++)
        {
            var tile = page.Tiles[i];
            int r = i / cols;
            int c = i % cols;
            tile.Row = r;
            tile.Column = c;

            var card = BuildTileCard(tile, i);
            Grid.SetRow(card, r);
            Grid.SetColumn(card, c);
            TilesGrid.Children.Add(card);
        }
    }

    private FrameworkElement BuildTileCard(DeckTileDto tile, int index)
    {
        var accentColor = TryParseHex(tile.AccentHex) ?? Color.FromArgb(255, 37, 99, 235);
        var badge = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(36, accentColor.R, accentColor.G, accentColor.B)),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new FontIcon
            {
                Glyph = string.IsNullOrWhiteSpace(tile.IconGlyph) ? "\uE768" : tile.IconGlyph,
                FontSize = 16,
                Foreground = new SolidColorBrush(accentColor)
            }
        };

        var titleText = new TextBlock
        {
            Text = tile.Title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var subText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(tile.Subtitle) ? tile.ActionType : tile.Subtitle,
            Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var content = new StackPanel { Spacing = 8, Padding = new Thickness(4) };
        content.Children.Add(badge);
        content.Children.Add(titleText);
        content.Children.Add(subText);

        var btn = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            MinHeight = 104,
            MinWidth = 148,
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(8),
            Opacity = tile.Enabled ? 1.0 : 0.55,
            CanDrag = true,
            AllowDrop = true
        };
        ToolTipService.SetToolTip(btn, $"{tile.Title} ({tile.ActionType})");

        var menu = new MenuFlyout();
        var editItem = new MenuFlyoutItem { Text = loc.T("common.edit") };
        editItem.Click += async (_, _) => await EditTileAsync(tile);
        var dupItem = new MenuFlyoutItem { Text = loc.T("common.duplicate") };
        dupItem.Click += async (_, _) => await DuplicateTileAsync(tile);
        var leftItem = new MenuFlyoutItem { Text = loc.T("deck.move_left"), IsEnabled = index > 0 };
        leftItem.Click += async (_, _) => await MoveTileAsync(index, index - 1);
        var rightItem = new MenuFlyoutItem { Text = loc.T("deck.move_right"), IsEnabled = ActivePage is not null && index < ActivePage.Tiles.Count - 1 };
        rightItem.Click += async (_, _) => await MoveTileAsync(index, index + 1);
        var delItem = new MenuFlyoutItem { Text = loc.T("common.delete") };
        delItem.Click += async (_, _) => await DeleteTileAsync(tile);
        menu.Items.Add(editItem);
        menu.Items.Add(dupItem);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(leftItem);
        menu.Items.Add(rightItem);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(delItem);
        btn.ContextFlyout = menu;

        btn.DragStarting += (_, args) =>
        {
            draggedTileId = tile.Id;
            args.Data.RequestedOperation = DataPackageOperation.Move;
        };
        btn.DragOver += (_, args) => args.AcceptedOperation = DataPackageOperation.Move;
        btn.Drop += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(draggedTileId) || draggedTileId == tile.Id || ActivePage is null) return;
            int fromIdx = ActivePage.Tiles.FindIndex(t => t.Id == draggedTileId);
            int toIdx = ActivePage.Tiles.FindIndex(t => t.Id == tile.Id);
            draggedTileId = null;
            if (fromIdx >= 0 && toIdx >= 0 && fromIdx != toIdx)
                await MoveTileAsync(fromIdx, toIdx);
        };

        btn.Click += async (_, _) =>
        {
            string prevSub = subText.Text;
            subText.Text = loc.T("deck.running");
            btn.IsEnabled = false;
            try
            {
                var res = await daemon.CallAsync(DaemonOperations.DeckInvoke, new { tileId = tile.Id });
                bool ok = res.Bool("success");
                string msg = res.Str("message", "");
                ShowStatus(ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning, tile.Title, msg);
            }
            catch (Exception ex)
            {
                ShowStatus(InfoBarSeverity.Error, tile.Title, ex.Message);
            }
            finally
            {
                subText.Text = prevSub;
                btn.IsEnabled = true;
            }
        };

        return btn;
    }

    private async Task SaveConfigAsync(string? toast = null)
    {
        if (config is null) return;
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.DeckSave, config);
            if (res.TryGetProperty("config", out var cfgEl))
                config = JsonSerializer.Deserialize<DeckConfigDto>(cfgEl.GetRawText(), Json);
            BindControls();
            if (!string.IsNullOrWhiteSpace(toast))
                ShowStatus(InfoBarSeverity.Success, loc.T("deck.title"), toast);
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, loc.T("deck.title"), ex.Message);
        }
    }

    private async void OnProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (bindingUi || config is null || ProfileCombo.SelectedItem is not ComboBoxItem { Tag: string pid }) return;
        selectedPageIndex = 0;
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.DeckProfileSet, new { profileId = pid });
            if (res.TryGetProperty("config", out var cfgEl))
                config = JsonSerializer.Deserialize<DeckConfigDto>(cfgEl.GetRawText(), Json);
            BindControls();
        }
        catch (Exception ex) { ShowStatus(InfoBarSeverity.Error, loc.T("deck.title"), ex.Message); }
    }

    private void OnPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (bindingUi || PageCombo.SelectedItem is not ComboBoxItem { Tag: int idx }) return;
        selectedPageIndex = idx;
        RenderGrid();
    }

    private async void OnLayoutChanged(object sender, SelectionChangedEventArgs e)
    {
        if (bindingUi || ActiveProfile is null || LayoutCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (int.TryParse(tag, out int cols))
        {
            ActiveProfile.Columns = cols;
            await SaveConfigAsync();
        }
    }

    private async void OnAddTileClick(object sender, RoutedEventArgs e)
    {
        if (ActivePage is null) return;
        var tile = new DeckTileDto
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Title = "Play / Pause",
            Subtitle = "Media",
            IconGlyph = "\uE768",
            AccentHex = "#2563EB",
            ActionType = "media.toggle",
            Enabled = true
        };
        if (await ShowTileEditorDialogAsync(tile))
        {
            ActivePage.Tiles.Add(tile);
            await SaveConfigAsync(loc.T("deck.saved"));
        }
    }

    private async Task EditTileAsync(DeckTileDto tile)
    {
        if (await ShowTileEditorDialogAsync(tile))
            await SaveConfigAsync(loc.T("deck.saved"));
    }

    private async Task DuplicateTileAsync(DeckTileDto tile)
    {
        if (ActivePage is null) return;
        ActivePage.Tiles.Add(new DeckTileDto
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Title = tile.Title + " (Copy)",
            Subtitle = tile.Subtitle,
            IconGlyph = tile.IconGlyph,
            AccentHex = tile.AccentHex,
            ActionType = tile.ActionType,
            Parameters = new Dictionary<string, string>(tile.Parameters, StringComparer.OrdinalIgnoreCase),
            Enabled = tile.Enabled
        });
        await SaveConfigAsync(loc.T("deck.saved"));
    }

    private async Task MoveTileAsync(int fromIdx, int toIdx)
    {
        if (ActivePage is null) return;
        var item = ActivePage.Tiles[fromIdx];
        ActivePage.Tiles.RemoveAt(fromIdx);
        ActivePage.Tiles.Insert(toIdx, item);
        await SaveConfigAsync();
    }

    private async Task DeleteTileAsync(DeckTileDto tile)
    {
        if (ActivePage is null) return;
        ActivePage.Tiles.Remove(tile);
        await SaveConfigAsync(loc.T("deck.saved"));
    }

    private async void OnNewProfileClick(object sender, RoutedEventArgs e)
    {
        if (config is null) return;
        var nameBox = new TextBox { PlaceholderText = "Music / Study / Gaming" };
        var dlg = new ContentDialog
        {
            Title = loc.T("deck.new_profile"),
            Content = nameBox,
            PrimaryButtonText = loc.T("common.add"),
            CloseButtonText = loc.T("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(nameBox.Text))
            return;

        string id = Guid.NewGuid().ToString("N")[..8];
        config.Profiles.Add(new DeckProfileDto
        {
            Id = id,
            Name = nameBox.Text.Trim(),
            Columns = 4,
            Rows = 3,
            Pages = [new DeckPageDto { Id = Guid.NewGuid().ToString("N")[..8], Title = "Page 1" }]
        });
        config.ActiveProfileId = id;
        selectedPageIndex = 0;
        await SaveConfigAsync(loc.T("deck.saved"));
    }

    private async void OnNewPageClick(object sender, RoutedEventArgs e)
    {
        if (ActiveProfile is null) return;
        int n = ActiveProfile.Pages.Count + 1;
        ActiveProfile.Pages.Add(new DeckPageDto { Id = Guid.NewGuid().ToString("N")[..8], Title = $"{loc.T("deck.page")} {n}" });
        selectedPageIndex = ActiveProfile.Pages.Count - 1;
        await SaveConfigAsync(loc.T("deck.saved"));
    }

    private async void OnApplyPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string presetId }) return;
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.DeckPresetApply, new { presetId, replaceActive = false });
            if (res.TryGetProperty("config", out var cfgEl))
                config = JsonSerializer.Deserialize<DeckConfigDto>(cfgEl.GetRawText(), Json);
            selectedPageIndex = 0;
            BindControls();
            ShowStatus(InfoBarSeverity.Success, loc.T("deck.title"), loc.T("deck.preset_applied"));
        }
        catch (Exception ex) { ShowStatus(InfoBarSeverity.Error, loc.T("deck.title"), ex.Message); }
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (config is null) return;
        var pkg = new DataPackage();
        pkg.SetText(JsonSerializer.Serialize(config, Json));
        Clipboard.SetContent(pkg);
        ShowStatus(InfoBarSeverity.Success, loc.T("deck.export"), "Stream Deck JSON copied to clipboard.");
    }

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        var box = new TextBox { AcceptsReturn = true, Height = 220, PlaceholderText = "{ \"schemaVersion\": 1, ... }" };
        var dlg = new ContentDialog
        {
            Title = loc.T("deck.import"),
            Content = box,
            PrimaryButtonText = loc.T("common.apply"),
            CloseButtonText = loc.T("common.cancel"),
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(box.Text))
            return;

        try
        {
            var imported = JsonSerializer.Deserialize<DeckConfigDto>(box.Text, Json);
            if (imported is null || imported.Profiles.Count == 0)
                throw new InvalidDataException("Invalid Stream Deck JSON.");
            config = imported;
            selectedPageIndex = 0;
            await SaveConfigAsync(loc.T("deck.saved"));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, loc.T("deck.import"), ex.Message);
        }
    }

    private async Task<bool> ShowTileEditorDialogAsync(DeckTileDto tile)
    {
        var actionCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var entry in catalog)
            actionCombo.Items.Add(new ComboBoxItem { Content = $"{entry.Category}: {entry.DisplayName}", Tag = entry });
        int selIdx = catalog.FindIndex(c => string.Equals(c.ActionType, tile.ActionType, StringComparison.OrdinalIgnoreCase));
        actionCombo.SelectedIndex = selIdx >= 0 ? selIdx : 0;

        var titleBox = new TextBox { Header = loc.T("deck.tile_title"), Text = tile.Title };
        var subBox = new TextBox { Header = loc.T("deck.tile_subtitle"), Text = tile.Subtitle ?? "" };
        var paramBox = new TextBox
        {
            Header = loc.T("deck.tile_param"),
            Text = tile.Parameters.Values.FirstOrDefault() ?? ""
        };
        var colorBox = new TextBox { Header = loc.T("deck.tile_color"), Text = tile.AccentHex ?? "#2563EB" };

        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        panel.Children.Add(actionCombo);
        panel.Children.Add(titleBox);
        panel.Children.Add(subBox);
        panel.Children.Add(paramBox);
        panel.Children.Add(colorBox);

        var dlg = new ContentDialog
        {
            Title = loc.T("deck.edit_tile"),
            Content = panel,
            PrimaryButtonText = loc.T("common.save"),
            CloseButtonText = loc.T("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary)
            return false;

        if (actionCombo.SelectedItem is ComboBoxItem { Tag: CatalogEntry chosen })
        {
            tile.ActionType = chosen.ActionType;
            tile.IconGlyph = chosen.DefaultGlyph;
            tile.Parameters.Clear();
            if (chosen.ParameterKeys.Length > 0 && !string.IsNullOrWhiteSpace(paramBox.Text))
                tile.Parameters[chosen.ParameterKeys[0]] = paramBox.Text.Trim();
        }
        tile.Title = string.IsNullOrWhiteSpace(titleBox.Text) ? tile.Title : titleBox.Text.Trim();
        tile.Subtitle = string.IsNullOrWhiteSpace(subBox.Text) ? null : subBox.Text.Trim();
        tile.AccentHex = string.IsNullOrWhiteSpace(colorBox.Text) ? "#2563EB" : colorBox.Text.Trim();
        return true;
    }

    private static Color? TryParseHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        string clean = hex.Trim().TrimStart('#');
        if (clean.Length == 6 && uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            return Color.FromArgb(255, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
        return null;
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }
}
