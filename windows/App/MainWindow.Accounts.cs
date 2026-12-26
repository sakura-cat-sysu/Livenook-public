using System.Runtime.InteropServices.WindowsRuntime;
using Livenook.Core;
using Livenook.Core.Auth;
using Livenook.Core.Protocol;
using Livenook.Core.Session;
using Livenook.Platform;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace Livenook.App;

public sealed partial class MainWindow
{
    private QrLoginController? _activeQrLogin;
    private ContentDialog? _activeQrDialog;

    private async void OnLockedQualityClicked(LockedQualityAction action) =>
        await ShowQrLoginDialogAsync(action.SiteCode, action.QualityKey, action.QualityName, boundToRoom: true);

    private async void OnLogoutRequested(string siteCode) => await _session.LogoutAccountAsync(siteCode);

    // Both local changes and silent renewals arrive through the same session event.
    private void OnAuthEventReceived(AuthUpdateEvent ev) => SyncAccountMenus();

    private void SyncAccountMenus()
    {
        var biliLogged = SyncAccountItem(BiliAccountMenuItem, "bili", "哔哩哔哩");
        var douyuLogged = SyncAccountItem(DouyuAccountMenuItem, "douyu", "斗鱼");

        var label = (biliLogged, douyuLogged) switch
        {
            (true, true) => "已登录 2",
            (true, false) => "已登录 B站",
            (false, true) => "已登录 斗鱼",
            _ => "游客模式",
        };
        if (AccountMenuButtonText.Text != label)
        {
            AccountMenuButtonText.Text = label;
            Motion.FadeIn(AccountMenuButtonText, 0.35f);
        }

        AutomationProperties.SetName(AccountMenuButton, $"账号，{label}");
    }

    private static IconElement CreateLogoutIcon() =>
        (IconElement)((DataTemplate)Application.Current.Resources["LogoutIcon"]).LoadContent();

    private bool SyncAccountItem(MenuFlyoutItem item, string siteCode, string platformName)
    {
        var loggedIn = _accountStore.IsLoggedIn(siteCode);
        item.Icon = loggedIn ? CreateLogoutIcon() : new FontIcon { Glyph = "\uE77B", FontSize = 14 };
        if (!loggedIn)
        {
            item.Text = $"扫码登录{platformName}…";
            return false;
        }

        var nick = _accountStore.GetAccountName(siteCode);
        item.Text = string.IsNullOrEmpty(nick) ? $"退出{platformName}登录" : $"退出{platformName}登录（{nick}）";
        return true;
    }

    private async void OnBiliAccountClick(object sender, RoutedEventArgs e) => await ToggleAccountAsync("bili");

    private async void OnDouyuAccountClick(object sender, RoutedEventArgs e) => await ToggleAccountAsync("douyu");

    private Task ToggleAccountAsync(string siteCode) => _accountStore.IsLoggedIn(siteCode)
        ? _session.LogoutAccountAsync(siteCode)
        : ShowQrLoginDialogAsync(siteCode, targetKey: string.Empty, targetName: string.Empty, boundToRoom: false);

    private static void RenderQrCode(Image target, string url)
    {
        var data = QrCodeRenderer.RenderBgra(url, targetPixelSize: 180);
        if (data is null)
        {
            return;
        }

        var bitmap = new WriteableBitmap(data.Width, data.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(data.BgraPixels, 0, data.BgraPixels.Length);
        }

        bitmap.Invalidate();
        target.Source = bitmap;
    }

    private async Task ShowQrLoginDialogAsync(string siteCode, string targetKey, string targetName, bool boundToRoom)
    {
        if (
            _closing
            || RootGrid.XamlRoot is null
            || HasActiveModalDialog
            || !ProtocolContracts.SupportedAuthSites.Contains(siteCode)
        )
        {
            return;
        }

        var platformName = RoomLink.FindByCode(siteCode)?.Name ?? siteCode;
        var boundSessionId = boundToRoom ? _session.SessionId : (Guid?)null;
        var controller = new QrLoginController(
            siteCode,
            platformName,
            targetKey,
            targetName,
            boundToRoom,
            boundSessionId,
            CreateAuthWorker,
            DispatchToUi
        );

        var qrImage = new Image { Width = 180, Height = 180, Stretch = Stretch.Uniform };
        var expiredOverlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x96, 0x00, 0x00, 0x00)),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = "二维码已过期",
                Foreground = WhiteBrush,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var spinner = new ProgressRing
        {
            IsActive = true,
            Style = (Style)Application.Current.Resources["LoginProgress"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        AutomationProperties.SetName(spinner, "正在加载登录二维码");
        var cardGrid = new Grid { Width = 204, Height = 204 };
        cardGrid.Children.Add(qrImage);
        cardGrid.Children.Add(expiredOverlay);
        cardGrid.Children.Add(spinner);

        var qrCard = new Border
        {
            Width = 204,
            Height = 204,
            CornerRadius = new CornerRadius(12),
            Background = WhiteBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = cardGrid,
        };

        var subtitleText = new TextBlock
        {
            Text = controller.SubtitleText,
            Foreground = DimTextBrush,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        };
        var statusText = new TextBlock
        {
            Text = controller.StatusText,
            Foreground = DimTextBrush,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        };

        var contentStack = new StackPanel
        {
            Spacing = 12,
            Width = 280,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        contentStack.Children.Add(subtitleText);
        contentStack.Children.Add(qrCard);
        contentStack.Children.Add(statusText);

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = $"登录{platformName}",
            Content = contentStack,
            PrimaryButtonText = "刷新二维码",
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "取消",
        };

        var lastRenderedUrl = string.Empty;
        string? succeededPayload = null;

        void SyncQrDialog()
        {
            spinner.IsActive = controller.ShowSpinner;
            spinner.Visibility = controller.ShowSpinner ? Visibility.Visible : Visibility.Collapsed;
            if (controller.ShowExpiredOverlay && expiredOverlay.Visibility != Visibility.Visible)
            {
                expiredOverlay.Visibility = Visibility.Visible;
                Motion.FadeIn(expiredOverlay, 0, 150);
            }
            else if (!controller.ShowExpiredOverlay)
            {
                expiredOverlay.Visibility = Visibility.Collapsed;
            }

            if (statusText.Text != controller.StatusText)
            {
                statusText.Text = controller.StatusText;
                Motion.FadeIn(statusText, 0.5f);
            }

            statusText.Foreground = controller.Phase switch
            {
                QrLoginPhase.Scanned or QrLoginPhase.Succeeded => AccentBrush,
                QrLoginPhase.Expired or QrLoginPhase.Error => ErrorBrush,
                _ => DimTextBrush,
            };
            dialog.IsPrimaryButtonEnabled = controller.CanRefresh;

            if (!string.IsNullOrEmpty(controller.QrUrl) && controller.QrUrl != lastRenderedUrl)
            {
                lastRenderedUrl = controller.QrUrl;
                RenderQrCode(qrImage, lastRenderedUrl);
            }
        }

        controller.StateChanged += SyncQrDialog;
        controller.Succeeded += payload =>
        {
            succeededPayload = payload;
            DismissDialogSafe(dialog);
        };

        dialog.PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;
            _ = controller.RefreshAsync();
        };

        _activeQrLogin = controller;
        _activeQrDialog = dialog;

        try
        {
            _ = controller.StartAsync();
            await ShowModalDialogAsync(dialog);

            if (!string.IsNullOrEmpty(succeededPayload))
            {
                await _session.ApplyAccountLoginAsync(siteCode, succeededPayload, targetKey, boundSessionId);
            }
            else
            {
                await controller.CancelAsync();
            }
        }
        finally
        {
            if (ReferenceEquals(_activeQrDialog, dialog))
            {
                _activeQrDialog = null;
            }

            if (ReferenceEquals(_activeQrLogin, controller))
            {
                _activeQrLogin = null;
            }

            await controller.DisposeAsync();
        }
    }

    private async Task CancelActiveQrLoginAsync()
    {
        var controller = _activeQrLogin;
        var dialog = _activeQrDialog;
        if (controller is not null)
        {
            await controller.CancelAsync();
        }

        DismissDialogSafe(dialog);
    }
}
