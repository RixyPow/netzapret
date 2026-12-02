using System.Windows;

namespace NetZapret.ModApi;

/// <summary>
/// Точка входа мода NetZapret.
/// </summary>
/// <remarks>
/// Входная сборка мода (<c>entry</c> в <c>mod.json</c>) должна содержать один
/// публичный неабстрактный класс, реализующий этот интерфейс и имеющий открытый
/// конструктор без параметров.
/// </remarks>
public interface IMod
{
    /// <summary>
    /// Вызывается один раз при загрузке мода в процесс приложения.
    /// </summary>
    /// <remarks>
    /// Окно программы может закрываться в трей и создаваться заново — сам мод
    /// при этом остаётся загруженным, а зарегистрированные вкладки хост
    /// подставляет в каждое новое окно автоматически.
    /// </remarks>
    void Initialize(IModContext context);

    /// <summary>
    /// Вызывается при отключении мода или завершении работы программы.
    /// </summary>
    void Shutdown()
    {
    }

    /// <summary>
    /// Создаёт содержимое окна настроек мода (кнопка «Настройки» на вкладке «Моды»).
    /// </summary>
    /// <remarks>
    /// Возвращаемый элемент автоматически наследует цвета и стили текущей темы
    /// NetZapret (<c>Card</c>, <c>Primary</c>, <c>Ghost</c>, <c>Text</c>,
    /// <c>Muted</c>, <c>Accent</c>, <c>Surface</c> и др.). Верните <c>null</c>,
    /// если у мода нет отдельного окна настроек.
    /// </remarks>
    FrameworkElement? CreateSettingsView() => null;
}

/// <summary>
/// Описание вкладки, которую мод добавляет в боковое меню NetZapret.
/// </summary>
/// <param name="Id">
/// Внутренний идентификатор вкладки в пределах мода (латиница, цифры, дефис).
/// </param>
/// <param name="Title">Название пункта в боковом меню.</param>
/// <param name="Glyph">
/// Знак из шрифта <c>Segoe Fluent Icons</c> / <c>Segoe MDL2 Assets</c>
/// (например, <c>"\uEA86"</c>). Пустое значение заменяется значком по умолчанию.
/// </param>
/// <param name="CreateView">
/// Фабрика содержимого вкладки. Вызывается в потоке окна при каждом открытии
/// раздела, как у встроенных вкладок NetZapret.
/// </param>
public sealed record ModTab(
    string Id,
    string Title,
    string Glyph,
    Func<FrameworkElement> CreateView);

/// <summary>
/// Сведения о загруженном моде и его каталогах на диске.
/// </summary>
/// <param name="Id">Уникальный идентификатор из <c>mod.json</c>.</param>
/// <param name="Name">Отображаемое название мода.</param>
/// <param name="Version">Версия мода.</param>
/// <param name="Author">Автор мода.</param>
/// <param name="Description">Краткое описание.</param>
/// <param name="Directory">Папка с файлами мода (<c>mods\&lt;id&gt;\</c>).</param>
/// <param name="DataDirectory">
/// Папка личных данных и настроек мода (<c>mods\&lt;id&gt;\data\</c>).
/// Сохраняется при обновлении мода из каталога.
/// </param>
public sealed record ModMetadata(
    string Id,
    string Name,
    string Version,
    string Author,
    string? Description,
    string Directory,
    string DataDirectory);

/// <summary>
/// Доступные моду возможности хоста NetZapret.
/// </summary>
public interface IModContext
{
    /// <summary>Версия контракта API, предоставляемого программой.</summary>
    int ApiVersion { get; }

    /// <summary>Версия самой программы NetZapret.</summary>
    string HostVersion { get; }

    /// <summary>Сведения о текущем моде и его папках.</summary>
    ModMetadata Mod { get; }

    /// <summary>
    /// Тёмная ли сейчас тема оформления окна.
    /// </summary>
    bool IsDarkTheme { get; }

    /// <summary>
    /// Срабатывает при смене темы оформления в окне (в потоке окна).
    /// </summary>
    event Action? ThemeChanged;

    /// <summary>
    /// Регистрирует вкладку мода в боковом меню главного окна.
    /// </summary>
    void RegisterTab(ModTab tab);

    /// <summary>
    /// Пишет сообщение в журнал NetZapret с пометкой мода.
    /// </summary>
    void Log(string message);

    /// <summary>
    /// Переключает главное окно на указанный раздел (встроенный или вкладку мода).
    /// </summary>
    void OpenSection(string sectionKey);
}
