using Avalonia.Controls;
using Avalonia.Controls.Templates;
using NetZapret.App.ViewModels;
using NetZapret.App.Views;

namespace NetZapret.App;

/// <summary>
/// Сопоставляет ViewModel раздела его представлению без рефлексии.
/// </summary>
public sealed class ViewLocator : IDataTemplate
{
    public Control? Build(object? param) => param switch
    {
        HomeViewModel => new HomeView(),
        VpnViewModel => new VpnView(),
        DesyncViewModel => new DesyncView(),
        RoutesViewModel => new RoutesView(),
        DiagnosticsViewModel => new DiagnosticsView(),
        AppearanceViewModel => new AppearanceView(),
        SectionPlaceholderViewModel => new SectionPlaceholderView(),
        _ => new TextBlock { Text = param?.ToString() ?? string.Empty },
    };

    public bool Match(object? data) => data is PageViewModelBase;
}
