using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StellarisAIBridge.App.Services;

namespace StellarisAIBridge.App.ViewModels;

/// <summary>
/// Keeps the existing WPF navigation contract while the dashboard content is hosted by WebView2.
/// All dashboard data remains owned by <see cref="DashboardStateService"/>.
/// </summary>
public sealed partial class DashboardViewModel(DashboardStateService state) : ObservableObject
{
    [RelayCommand]
    public Task RefreshAsync() => state.RefreshAsync();
}
