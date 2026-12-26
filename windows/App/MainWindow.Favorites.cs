using Livenook.Core;
using Livenook.Core.Favorites;
using Livenook.Core.Protocol;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;

namespace Livenook.App;

public sealed partial class MainWindow
{
    private readonly List<(string Address, Ellipse Dot, TextBlock Label)> _favoriteBadges = [];
    private (int Count, SavedRoom? Saved)? _renderedFavorite;

    private RoomLink? FavoriteInputLink => _session.GetInputLink(_library);

    private void SyncFavoritesToolbar()
    {
        var count = _library.Rooms.Count;
        var saved = _library.FindRoom(FavoriteInputLink);
        if (_renderedFavorite == (count, saved))
        {
            return;
        }

        _renderedFavorite = (count, saved);
        FavoritesCountText.Text = count == 0 ? string.Empty : count.ToString();
        AutomationProperties.SetName(FavoritesButton, $"收藏夹，{count} 个直播间");
        StarIcon.Glyph = saved is null ? "\uE734" : "\uE735";
        StarIcon.Foreground = saved is null ? DimTextBrush : StarGoldBrush;
        var tip = saved is null
            ? "收藏输入框中的直播间（Ctrl+D）"
            : $"编辑收藏「{saved.Name}」（Ctrl+D）";
        ToolTipService.SetToolTip(StarButton, tip);
        AutomationProperties.SetName(StarButton, saved is null ? "收藏输入框中的直播间" : "编辑收藏");
    }

    private void OnFavoritesFlyoutOpening(object? sender, object e)
    {
        if (_library.LoadError is not null)
        {
            FavoritesFlyout.Hide();
            _ = ShowLibraryWarningAsync(_library.LoadError);
            return;
        }

        RenderFavoritesFlyout(reset: true);
        _ = _statusChecks.RefreshAsync(_library.Rooms, force: false);
    }

    private async void OnRefreshStatusClick(object sender, RoutedEventArgs e)
    {
        Motion.Rotate((FontIcon)RefreshStatusButton.Content);
        await _statusChecks.RefreshAsync(_library.Rooms, force: true);
    }

    private void RenderFavoritesFlyout(bool reset)
    {
        var items = _library.Rooms;
        var liveCount = items.Count(r => _statusChecks.GetStatus(r.Address) == BroadcastStatus.Live);

        FavoritesLiveCountText.Text = items.Count == 0 || (_statusChecks.IsBusy && _statusChecks.Progress == 0)
            ? "收藏夹"
            : $"{liveCount} 人直播中";
        RefreshStatusButton.IsEnabled = items.Count > 0 && !_statusChecks.IsBusy;

        if (items.Count == 0)
        {
            FavoritesStatusFooter.Text = "选择平台并填写链接或房间号后点 ☆ 收藏";
        }
        else if (_statusChecks.IsBusy)
        {
            FavoritesStatusFooter.Text = $"正在查询开播状态  {_statusChecks.Progress} / {_statusChecks.Total}";
        }
        else if (_statusChecks.LastCheckedUtc is { } checkedAt)
        {
            var stamp = checkedAt.ToLocalTime().ToString("HH:mm:ss");
            var hasUnknown = _statusChecks.States.Values.Contains(BroadcastStatus.Unknown);
            FavoritesStatusFooter.Text = hasUnknown
                ? $"{stamp} 更新  ·  部分房间无法确认，请稍后刷新"
                : $"{stamp} 更新";
        }
        else
        {
            FavoritesStatusFooter.Text = "等待查询开播状态";
        }

        // Keep the actual buttons in place while results arrive, including the one under the pointer.
        if (!reset && _statusChecks.IsBusy)
        {
            UpdateFavoriteBadges();
            return;
        }

        var ordered = _statusChecks.SortRooms(items);
        _favoriteBadges.Clear();
        FavoritesListPanel.Children.Clear();
        if (ordered.Count == 0)
        {
            FavoritesListPanel.Children.Add(new TextBlock
            {
                Text = "暂无收藏直播间",
                Foreground = DimTextBrush,
                FontSize = 13,
                Margin = new Thickness(4, 12, 4, 12),
            });
            return;
        }

        foreach (var room in ordered)
        {
            if (RoomLink.Parse(room.Address) is { } link)
            {
                FavoritesListPanel.Children.Add(CreateFavoriteRow(room, link));
            }
        }

        UpdateFavoriteBadges();
    }

    private Grid CreateFavoriteRow(SavedRoom room, RoomLink link)
    {
        var rowGrid = new Grid
        {
            ColumnSpacing = 4,
            Background = (SolidColorBrush)Application.Current.Resources["ButtonBackground"],
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3, 2, 3, 2),
        };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var mainContent = new Grid { ColumnSpacing = 8 };
        mainContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mainContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        mainContent.Children.Add(new TextBlock
        {
            Text = room.Name,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var statusBadge = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        statusBadge.Children.Add(dot);
        statusBadge.Children.Add(label);
        _favoriteBadges.Add((room.Address, dot, label));
        Grid.SetColumn(statusBadge, 1);

        mainContent.Children.Add(statusBadge);

        var playRowButton = new Button
        {
            Style = ActionStyle,
            Content = mainContent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 0, 8, 0),
            Background = new SolidColorBrush(Colors.Transparent),
        };
        playRowButton.Click += async (_, _) =>
        {
            FavoritesFlyout.Hide();
            await _session.PlayRoomAsync(link);
        };

        var editBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE712", FontSize = 14 },
            Style = (Style)Application.Current.Resources["QuietIcon"],
        };
        AutomationProperties.SetName(editBtn, $"编辑收藏 {room.Name}");
        ToolTipService.SetToolTip(editBtn, "改名或移除收藏");
        editBtn.Click += async (_, _) =>
        {
            FavoritesFlyout.Hide();
            await ShowEditFavoriteDialogAsync(link);
        };
        Grid.SetColumn(editBtn, 1);

        rowGrid.Children.Add(playRowButton);
        rowGrid.Children.Add(editBtn);
        return rowGrid;
    }

    private void UpdateFavoriteBadges()
    {
        foreach (var (address, dot, label) in _favoriteBadges)
        {
            var status = _statusChecks.GetStatus(address);
            var text = StatusChecksController.GetStatusTitle(status);
            if (label.Text == text)
            {
                continue;
            }

            label.Text = text;
            label.Foreground = dot.Fill = Motion.Tint(dot.Fill, GetBroadcastBrush(status));
        }
    }

    private static SolidColorBrush GetBroadcastBrush(BroadcastStatus status) => status switch
    {
        BroadcastStatus.Live => AccentBrush,
        BroadcastStatus.Replay => ErrorBrush,
        BroadcastStatus.Checking => CheckingBrush,
        _ => DimTextBrush,
    };

    private async void OnStarClick(object sender, RoutedEventArgs e) => await PromptFavoriteCurrentInputAsync();

    private async Task PromptFavoriteCurrentInputAsync()
    {
        EnsureRoomInputVisible();

        var link = FavoriteInputLink;
        if (link is null)
        {
            _session.SetNotice("请先在输入框填写有效的直播间链接或房间号再收藏。", isError: true);
            FocusRoomInput();
            return;
        }

        await ShowEditFavoriteDialogAsync(link);
    }

    private async Task ShowEditFavoriteDialogAsync(RoomLink link)
    {
        if (_closing || RootGrid.XamlRoot is null || HasActiveModalDialog)
        {
            return;
        }

        if (_library.LoadError is not null)
        {
            await ShowLibraryWarningAsync(_library.LoadError);
            return;
        }

        var existing = _library.FindRoom(link);
        var active = _session.IsCurrentRoom(link);
        var sessionId = _session.SessionId;
        string GetAuthor() => active && _session.SessionId == sessionId && _session.AuthorName.Length > 0
            ? _session.AuthorName
            : _statusChecks.GetAuthor(link.Address);

        var author = GetAuthor();
        var defaultName = existing?.Name ?? (author.Length > 0 ? author : $"{link.Platform} {link.Code}");

        var nameBox = new TextBox
        {
            PlaceholderText = "收藏名称",
            Text = defaultName,
            MaxLength = RoomLibrary.MaxRoomNameLength,
        };
        AutomationProperties.SetName(nameBox, "收藏名称");
        nameBox.SelectAll();

        var panel = new StackPanel { Spacing = 8 };
        var subtitle = new TextBlock
        {
            Foreground = DimTextBrush,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        panel.Children.Add(subtitle);
        panel.Children.Add(nameBox);

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = existing is null ? "收藏直播间" : "编辑收藏",
            Content = panel,
            PrimaryButtonText = existing is null ? "收藏" : "保存",
            SecondaryButtonText = existing is null ? string.Empty : "移除收藏",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        void UpdateAuthor()
        {
            var current = GetAuthor();
            if (existing is not null)
            {
                subtitle.Text = current.Length > 0 ? $"{link.Platform} · {current}" : link.Platform;
            }
            else if (current.Length > 0 && nameBox.Text == defaultName)
            {
                nameBox.Text = current;
                nameBox.SelectAll();
            }
        }

        if (existing is not null)
        {
            UpdateAuthor();
            _statusChecks.Changed += UpdateAuthor;
        }
        else
        {
            subtitle.Text = $"{link.Platform} · {link.Code}";
        }

        if (active && _session.AuthorName.Length == 0)
        {
            _session.StateChanged += UpdateAuthor;
        }

        ContentDialogResult? result;
        try
        {
            result = await ShowModalDialogAsync(dialog);
        }
        finally
        {
            _session.StateChanged -= UpdateAuthor;
            _statusChecks.Changed -= UpdateAuthor;
        }

        if (result is null or ContentDialogResult.None)
        {
            return;
        }

        // A shared link can resolve while the new-favorite dialog is open.
        if (existing is null && active && _session.SessionId == sessionId
            && FavoriteInputLink is { } resolved && resolved != link && _session.IsCurrentRoom(resolved))
        {
            if (_library.FindRoom(resolved) is not null)
            {
                _session.SetNotice("该直播间已收藏，可点击星标编辑。");
                return;
            }

            link = resolved;
        }

        try
        {
            _library.Update(link, result == ContentDialogResult.Primary ? nameBox.Text : null);
            SyncFavoritesToolbar();
            if (existing is null && result == ContentDialogResult.Primary && _library.FindRoom(FavoriteInputLink) is not null)
            {
                Motion.Scale(StarIcon, 1, 200, 1.12f);
            }
        }
        catch (Exception ex)
        {
            await ShowLibraryWarningAsync(ex);
        }
    }

    private async Task ShowLibraryWarningAsync(Exception error)
    {
        if (_closing || RootGrid.XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "无法读写本机收藏夹",
            Content = new TextBlock
            {
                Text = $"{error.Message}\n{_library.FilePath}",
                TextWrapping = TextWrapping.Wrap,
            },
            CloseButtonText = "知道了",
        };
        await ShowModalDialogAsync(dialog);
    }
}
