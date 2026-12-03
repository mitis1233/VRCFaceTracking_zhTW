using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using VRCFaceTracking.Models;

namespace VRCFaceTracking.Views;

public partial class MainWindow : Window
{
    // 初始大小，需與 MainWindow.axaml 的 Width / Height 一致
    public const double DefaultWidth = 1280;
    public const double DefaultHeight = 800;

    private readonly WindowSettings _windowSettings = Ioc.Default.GetRequiredService<WindowSettings>();
    private bool _restoredSize;
    private readonly Task? _settingsLoadTask;

    public MainWindow()
    {
        // 設定檔讀取先丟到背景，和下面 XAML 載入（最耗時的一段）同時進行；ApplySavedSize() 再取結果
        _settingsLoadTask = Task.Run(() => _windowSettings.LoadAsync());

        InitializeComponent();

        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WindowIcon.ico");
            if (File.Exists(iconPath))
            {
                using var stream = File.OpenRead(iconPath);
                Icon = new WindowIcon(stream);
            }
        }
        catch { }
    }

    /// <summary>
    /// 啟動時呼叫：讀取設定，若「記住視窗大小」開啟就還原上次的大小。
    /// </summary>
    public void ApplySavedSize()
    {
        try
        {
            (_settingsLoadTask ?? Task.Run(() => _windowSettings.LoadAsync())).GetAwaiter().GetResult();

            // 0 代表尚未記錄；其餘只要不小於視窗本身的最小尺寸就還原（縮到很小也要記住）
            if (_windowSettings.RememberSize
                && _windowSettings.SavedWidth > 0
                && _windowSettings.SavedHeight > 0)
            {
                Width = Math.Max(_windowSettings.SavedWidth, MinWidth);
                Height = Math.Max(_windowSettings.SavedHeight, MinHeight);
                _restoredSize = true;
            }

            // 「啟動最小化」開啟時，視窗顯示前就先設為最小化
            if (_windowSettings.StartMinimized)
                WindowState = WindowState.Minimized;
        }
        catch { }

        // 載入完成後才開始監聽，避免載入過程觸發儲存
        _windowSettings.PropertyChanged += OnWindowSettingsChanged;
    }

    /// <summary>
    /// 把視窗大小（以及位置）調整回初始狀態。
    /// </summary>
    public void ResetSize()
    {
        WindowState = WindowState.Normal;
        Width = DefaultWidth;
        Height = DefaultHeight;

        try
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen != null)
            {
                var area = screen.WorkingArea;
                var w = (int)(DefaultWidth * screen.Scaling);
                var h = (int)(DefaultHeight * screen.Scaling);
                Position = new PixelPoint(
                    area.X + Math.Max(0, (area.Width - w) / 2),
                    area.Y + Math.Max(0, (area.Height - h) / 2));
            }
        }
        catch { }

        if (_windowSettings.RememberSize)
        {
            _windowSettings.SavedWidth = DefaultWidth;
            _windowSettings.SavedHeight = DefaultHeight;
            _ = SaveSettingsAsync();
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // 還原的大小如果比目前螢幕還大（例如換過螢幕），縮到放得下為止
        if (!_restoredSize) return;
        try
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen == null) return;

            var maxWidth = screen.WorkingArea.Width / screen.Scaling;
            var maxHeight = screen.WorkingArea.Height / screen.Scaling;
            if (ClientSize.Width > maxWidth) Width = maxWidth;
            if (ClientSize.Height > maxHeight) Height = maxHeight;
        }
        catch { }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;

        // 只有「記住視窗大小」開啟、且視窗是一般狀態（非最大化 / 最小化）時才記錄
        if (!_windowSettings.RememberSize || WindowState != WindowState.Normal) return;

        CaptureSize();
        try
        {
            // 放到背景執行緒再等待，避免卡在 UI 執行緒造成死結
            Task.Run(() => _windowSettings.SaveAsync()).GetAwaiter().GetResult();
        }
        catch { }
    }

    private void OnWindowSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WindowSettings.StartMinimized))
        {
            _ = SaveSettingsAsync();
            return;
        }

        if (e.PropertyName != nameof(WindowSettings.RememberSize)) return;

        // 剛打開開關時，先把目前大小記下來，之後就算程式異常結束也有紀錄
        if (_windowSettings.RememberSize && WindowState == WindowState.Normal)
            CaptureSize();

        _ = SaveSettingsAsync();
    }

    private void CaptureSize()
    {
        var width = Math.Round(ClientSize.Width);
        var height = Math.Round(ClientSize.Height);
        if (width <= 0 || height <= 0) return;

        _windowSettings.SavedWidth = width;
        _windowSettings.SavedHeight = height;
    }

    private async Task SaveSettingsAsync()
    {
        try
        {
            await _windowSettings.SaveAsync();
        }
        catch { }
    }
}
