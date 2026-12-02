using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using VRCFaceTracking.Contracts;

namespace VRCFaceTracking.Views;

public partial class ShellPage : UserControl
{
    // 頁面改成「第一次切換過去才建立」。
    // 以前七個頁面（連同各自的 ViewModel、XAML）全部在視窗建構時一次建完，全都卡在顯示視窗之前。
    private readonly Dictionary<string, Control> _pages = new();

    private Control? _currentPage;

    public ShellPage()
    {
        InitializeComponent();

        // 首頁一定要立刻有。
        // 「模組設定」頁的 ViewModel 在建立當下會記下「目前已套用的設定」作為比較基準（用來顯示尚未套用的變更），
        // 為了不改變這個語意，它維持啟動時就建立；其餘頁面都延後。
        GetPage("Main");
        GetPage("ModuleConfig");

        // Select the first nav item and show the main page
        NavView.SelectedItem = NavView.MenuItems[0];
        ShowPage(GetPage("Main"));
    }

    private static Control CreatePage(string key) => key switch
    {
        "Output" => new OutputPage(),
        "ModuleConfig" => new ModuleConfigPage(),
        "ModuleRegistry" => new ModuleRegistryPage(),
        "Mutator" => new MutatorPage(),
        "ModuleManagement" => new ModuleManagementPage(),
        "Settings" => new SettingsPage(),
        _ => new MainPage()
    };

    private Control GetPage(string key)
    {
        if (_pages.TryGetValue(key, out var page))
            return page;

        page = CreatePage(key);
        page.IsVisible = false;
        PageContainer.Children.Add(page);
        _pages[key] = page;
        return page;
    }

    private void ShowPage(Control page)
    {
        if (_currentPage != null)
            _currentPage.IsVisible = false;

        page.IsVisible = true;
        _currentPage = page;

        // Notify module registry when navigated to so it loads data
        if (page is INotifyNavigated notifyNavigated)
            notifyNavigated.OnNavigatedTo();
    }

    private void OnNavigationSelectionChanged(object? sender, NavigationViewSelectionChangedEventArgs e)
    {
        if (e.IsSettingsSelected)
        {
            ShowPage(GetPage("Settings"));
            return;
        }

        if (e.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            var key = tag is "Main" or "Output" or "ModuleConfig" or "ModuleRegistry" or "Mutator" or "ModuleManagement"
                ? tag
                : "Main";
            ShowPage(GetPage(key));
        }
    }
}