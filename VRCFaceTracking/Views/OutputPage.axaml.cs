using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.DependencyInjection;
using VRCFaceTracking.Services.Logging;
using VRCFaceTracking.ViewModels;

namespace VRCFaceTracking.Views;

public partial class OutputPage : UserControl
{
    private OutputViewModel ViewModel => (OutputViewModel)DataContext!;
    private const double StickThreshold = 40;
    private bool _snapping;
    private bool _stickToBottom = true;

    public OutputPage()
    {
        InitializeComponent();
        DataContext = Ioc.Default.GetRequiredService<OutputViewModel>();

        LogItems.AddHandler(ScrollViewer.ScrollChangedEvent, OnLogItemsScrollChanged, RoutingStrategies.Bubble);
    }

    private void OnLogItemsScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_snapping || LogItems.Scroll is not { } scroll)
            return;

        var target = scroll.Extent.Height - scroll.Viewport.Height;

        // 「是否黏在底部」由使用者的捲動意圖決定，不再用事件前後的位置去推測：
        // 新記錄進來時範圍（Extent）會變大，若同一個事件裡使用者正好往上拖，
        // 舊寫法會誤以為「原本就在底部」而把畫面拉回底部，造成無法往上看。
        if (e.OffsetDelta.Y < 0)
        {
            // 使用者往上捲（滾輪、拖動捲軸、鍵盤）→ 停止自動跟隨
            _stickToBottom = false;
        }
        else if (e.OffsetDelta.Y > 0 && (target <= 0 || target - scroll.Offset.Y <= StickThreshold))
        {
            // 使用者自己捲回底部附近 → 恢復自動跟隨
            _stickToBottom = true;
        }

        if (!_stickToBottom || e.ExtentDelta.Y <= 0)
            return;

        if (target <= 0 || scroll.Offset.Y >= target)
            return;

        _snapping = true;
        try { scroll.Offset = scroll.Offset.WithY(target); }
        finally { _snapping = false; }
    }

    private async void CopyToClipboard_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var text = Ioc.Default.GetRequiredService<LogBufferProvider>().Snapshot();
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            await clipboard.SetTextAsync(text);
            StatusText.Text = "已複製到剪貼簿。";
        }
    }

    private async void SaveToFile_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "儲存記錄檔",
            SuggestedFileName = $"vrcft-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            FileTypeChoices = [new FilePickerFileType("文字檔") { Patterns = ["*.txt"] }]
        });

        if (file != null)
        {
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream);
            var text = Ioc.Default.GetRequiredService<LogBufferProvider>().Snapshot();
            await writer.WriteAsync(text);
            StatusText.Text = "記錄檔已儲存。";
        }
    }
}
