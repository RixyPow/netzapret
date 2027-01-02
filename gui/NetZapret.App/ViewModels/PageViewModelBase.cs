using CommunityToolkit.Mvvm.ComponentModel;

namespace NetZapret.App.ViewModels;

/// <summary>
/// Базовый класс ViewModel для любого раздела окна: задаёт заголовок и единую точку обновления данных.
/// </summary>
public abstract class PageViewModelBase : ObservableObject
{
    public abstract string PageTitle { get; }

    /// <summary>Перечитывает актуальные данные раздела при его открытии или по кнопке «Обновить».</summary>
    public virtual void Refresh()
    {
    }
}
