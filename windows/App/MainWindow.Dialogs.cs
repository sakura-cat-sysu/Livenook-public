using System.Runtime.InteropServices;
using Livenook.Core.Session;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Livenook.App;

public sealed partial class MainWindow
{
    private ContentDialog? _activeModalDialog;
    private Task? _activeModalTask;
    private ContentDialog? _activeKuaishouDialog;
    private Guid _activeKuaishouSessionId;

    private bool HasActiveModalDialog => _activeModalDialog is not null;

    private static void DismissDialogSafe(ContentDialog? dialog)
    {
        if (dialog is null)
        {
            return;
        }

        try
        {
            dialog.Hide();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Serializes WinUI 3 ContentDialog presentation so concurrent requests cannot throw COMException,
    /// while keeping keyboard shortcuts and fullscreen HUD auto-hide suspended for every modal dialog.
    /// </summary>
    private async Task<ContentDialogResult?> ShowModalDialogAsync(ContentDialog dialog, bool replaceExisting = false)
    {
        if (_closing || RootGrid.XamlRoot is null)
        {
            return null;
        }

        if (_activeModalDialog is not null)
        {
            if (!replaceExisting)
            {
                return null;
            }

            DismissDialogSafe(_activeModalDialog);
            if (_activeModalTask is { } previous)
            {
                await previous;
            }

            if (_closing || RootGrid.XamlRoot is null || _activeModalDialog is not null)
            {
                return null;
            }
        }

        _activeModalDialog = dialog;
        SetCursorHidden(false);
        _hudIdleTimer.Stop();

        var showTask = dialog.ShowAsync().AsTask();
        _activeModalTask = showTask;
        try
        {
            return await showTask;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (ReferenceEquals(_activeModalDialog, dialog))
            {
                _activeModalDialog = null;
            }

            if (ReferenceEquals(_activeModalTask, showTask))
            {
                _activeModalTask = null;
            }

            ResetHudIdleTimerIfNeeded();
        }
    }

    private async void OnKuaishouChoicesRequested(KuaishouChoiceRequest request)
    {
        if (_closing || RootGrid.XamlRoot is null)
        {
            return;
        }

        var picker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 260,
            MaxWidth = 440,
        };
        AutomationProperties.SetName(picker, "快手直播间");
        foreach (var candidate in request.Candidates)
        {
            var title = string.IsNullOrEmpty(candidate.Title)
                ? candidate.Name
                : $"{candidate.Name} · {candidate.Title}";
            picker.Items.Add(title);
        }

        if (picker.Items.Count > 0)
        {
            picker.SelectedIndex = 0;
        }

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = "来自快手直播首页的公开推荐",
            Foreground = DimTextBrush,
            FontSize = 13,
        });
        body.Children.Add(picker);

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "选择快手直播间",
            Content = body,
            PrimaryButtonText = "播放",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        _activeKuaishouDialog = dialog;
        _activeKuaishouSessionId = request.SessionId;
        try
        {
            var result = await ShowModalDialogAsync(dialog, replaceExisting: true);
            if (_session.SessionId != request.SessionId)
            {
                return;
            }

            var idx = picker.SelectedIndex;
            if (result == ContentDialogResult.Primary && idx >= 0 && idx < request.Candidates.Count)
            {
                await _session.ConfirmKuaishouChoiceAsync(request.SessionId, request.Candidates[idx].AnchorId);
            }
            else
            {
                await _session.CancelKuaishouChoiceAsync(request.SessionId);
            }
        }
        finally
        {
            if (ReferenceEquals(_activeKuaishouDialog, dialog))
            {
                _activeKuaishouDialog = null;
            }
        }
    }
}
