using LumaTranslate_WinUI.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LumaTranslate_WinUI.Controls;

public static class UpdateDialog
{
    public static async Task ShowAsync(
        XamlRoot xamlRoot,
        ReleaseUpdateInfo release,
        string currentTag,
        Func<Task> gracefulAppShutdownAsync)
    {
        Brush? secondaryBrush = Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out object? res)
            ? res as Brush
            : null;
        Brush? criticalBrush = Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out object? critRes)
            ? critRes as Brush
            : null;

        string releaseKind = release.IsPrerelease ? "Bản thử nghiệm sớm (Pre-release)" : "Bản chính thức (Stable)";
        string dateVi = release.PublishedAtUtc.ToLocalTime().ToString("HH:mm dd/MM/yyyy");
        string sizeTag = release.InstallerAsset is { SizeBytes: > 0 } a
            ? $" • ~{a.SizeBytes / 1048576.0:0.0} MB"
            : string.Empty;

        var summaryBlock = new TextBlock
        {
            Text = $"Phiên bản hiện tại: {currentTag}  ➔  Phiên bản mới: {release.TagName}\nLoại phát hành: {releaseKind} • Ngày phát hành: {dateVi}{sizeTag}",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        };

        var notesHeader = new TextBlock
        {
            Text = "Nội dung cập nhật:",
            FontSize = 12,
        };
        if (secondaryBrush is not null)
        {
            notesHeader.Foreground = secondaryBrush;
        }

        var notesText = new TextBlock
        {
            Text = CleanMarkdownForDisplay(release.BodyMarkdown),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontSize = 13,
        };

        var notesScroll = new ScrollViewer
        {
            MaxHeight = 190,
            Padding = new Thickness(12, 10, 12, 10),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Content = notesText,
        };
        if (Application.Current.Resources.TryGetValue("LayerFillColorDefaultBrush", out object? layerBg) && layerBg is Brush lb)
        {
            notesScroll.Background = lb;
        }
        if (Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out object? strokeRes) && strokeRes is Brush sb)
        {
            notesScroll.BorderBrush = sb;
        }

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(progressBar, "UpdateDownloadProgressBar");

        var statusText = new TextBlock
        {
            Text = release.InstallerAsset is not null
                ? "Nhấn '⚡ Tải & Cài đặt ngay' để tự động tải, kiểm tra SHA-256 và nâng cấp LumaTranslate (giữ nguyên môi trường AI & dữ liệu của bạn)."
                : "Bản phát hành này chưa có tệp .exe tự động; hãy mở trang GitHub Releases để tải thủ công.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
        };
        if (secondaryBrush is not null)
        {
            statusText.Foreground = secondaryBrush;
        }
        AutomationProperties.SetAutomationId(statusText, "UpdateDialogStatusText");

        var panel = new StackPanel
        {
            Spacing = 10,
            MinWidth = 460,
            MaxWidth = 560,
        };
        panel.Children.Add(summaryBlock);
        panel.Children.Add(notesHeader);
        panel.Children.Add(notesScroll);
        panel.Children.Add(progressBar);
        panel.Children.Add(statusText);

        using var downloadCts = new CancellationTokenSource();
        bool isDownloading = false;

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = $"Có bản cập nhật mới — {release.TagName}",
            Content = panel,
            PrimaryButtonText = release.InstallerAsset is not null ? "⚡ Tải & Cài đặt ngay" : string.Empty,
            SecondaryButtonText = "🌐 Xem trên GitHub",
            CloseButtonText = "Để sau",
            DefaultButton = ContentDialogButton.Primary,
        };

        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true; // Keep dialog open unless user chooses Close
            AppUpdateService.OpenUrlInBrowser(release.HtmlUrl);
        };

        dialog.Closing += (_, args) =>
        {
            if (isDownloading && args.Result == ContentDialogResult.None)
            {
                downloadCts.Cancel();
            }
        };

        dialog.PrimaryButtonClick += async (sender, args) =>
        {
            args.Cancel = true;
            if (isDownloading || release.InstallerAsset is null)
            {
                return;
            }

            isDownloading = true;
            sender.IsPrimaryButtonEnabled = false;
            sender.IsSecondaryButtonEnabled = false;
            sender.CloseButtonText = "Hủy tải";
            progressBar.Visibility = Visibility.Visible;
            if (secondaryBrush is not null)
            {
                statusText.Foreground = secondaryBrush;
            }

            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                progressBar.Value = p.Percent;
                statusText.Text = p.StatusVi;
            });

            try
            {
                string installerPath = await AppUpdateService.DownloadAndVerifyInstallerAsync(
                    release,
                    progress,
                    downloadCts.Token);

                sender.Hide();
                await AppUpdateService.LaunchInstallerAndExitAsync(installerPath, gracefulAppShutdownAsync);
            }
            catch (OperationCanceledException)
            {
                isDownloading = false;
                sender.IsPrimaryButtonEnabled = true;
                sender.IsSecondaryButtonEnabled = true;
                sender.CloseButtonText = "Đóng";
                progressBar.Visibility = Visibility.Collapsed;
                statusText.Text = "Đã hủy tải bản cập nhật.";
            }
            catch (Exception ex)
            {
                isDownloading = false;
                sender.IsPrimaryButtonEnabled = true;
                sender.IsSecondaryButtonEnabled = true;
                sender.CloseButtonText = "Đóng";
                if (criticalBrush is not null)
                {
                    statusText.Foreground = criticalBrush;
                }
                statusText.Text = $"Lỗi cập nhật tự động: {ex.Message}";
            }
        };

        await dialog.ShowAsync();
    }

    private static string CleanMarkdownForDisplay(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return "Không có ghi chú chi tiết.";
        }

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var sb = new System.Text.StringBuilder();
        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd();
            if (line.StartsWith("### "))
            {
                sb.AppendLine($"■ {line[4..].Replace("**", string.Empty)}");
            }
            else if (line.StartsWith("## "))
            {
                sb.AppendLine(line[3..].Replace("**", string.Empty));
            }
            else if (line.StartsWith("> "))
            {
                sb.AppendLine(line[2..].Replace("**", string.Empty).Replace("`", string.Empty));
            }
            else
            {
                sb.AppendLine(line.Replace("**", string.Empty).Replace("`", string.Empty));
            }
        }
        return sb.ToString().Trim();
    }
}
