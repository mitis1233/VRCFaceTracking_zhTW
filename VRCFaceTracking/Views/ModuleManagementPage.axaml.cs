using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using VRCFaceTracking.Contracts;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.ViewModels;

namespace VRCFaceTracking.Views;

public partial class ModuleManagementPage : UserControl, INotifyNavigated
{
    private readonly ILibManager _libManager;
    private readonly ModuleManagementViewModel _viewModel;
    private Task? _reloadTask;

    public ModuleManagementPage()
    {
        InitializeComponent();
        _viewModel = Ioc.Default.GetRequiredService<ModuleManagementViewModel>();
        DataContext = _viewModel;
        _libManager = Ioc.Default.GetRequiredService<ILibManager>();
    }

    public async void OnNavigatedTo() => await _viewModel.LoadAsync();

    private void ReloadButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_reloadTask is not null && !_reloadTask.IsCompleted)
        {
            return;
        }

        _reloadTask = Task.Run(async () =>
        {
            await _libManager.TeardownAllModules();
            await _libManager.Initialize();
            await Dispatcher.UIThread.InvokeAsync(_viewModel.MarkApplied);
        });
    }
}
