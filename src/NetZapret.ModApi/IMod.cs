using System.Windows;

namespace NetZapret.ModApi;

/// <summary>
/// Точка входа мода NetZapret.
/// </summary>
/// <remarks>
/// Входная сборка мода (<c>entry</c> в <c>mod.json</c>) должна содержать один
/// публичный неабстрактный класс, реализующий этот интерфейс (и/или
/// <see cref="ISupervisorMod"/>) и имеющий открытый конструктор без параметров.
/// </remarks>
public interface IMod
{
    /// <summary>
    /// Вызывается один раз при загрузке мода в процесс приложения.
    /// </summary>
    /// <remarks>
    /// Окно программы может закрываться в трей и создаваться заново — сам мод
    /// при этом остаётся загруженным, а зарегистрированные вкладки и кнопки хост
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
    /// NetZapret. Для быстрого оформления используйте <see cref="ModUi"/>.
    /// Верните <c>null</c>, если у мода нет отдельного окна настроек.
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
/// (например, <c>"\uEA86"</c>). Игнорируется, если задан <see cref="Icon"/>.
/// </param>
/// <param name="CreateView">
/// Фабрика содержимого вкладки. Вызывается в потоке окна при каждом открытии
/// раздела, как у встроенных вкладок NetZapret.
/// </param>
public sealed record ModTab(
    string Id,
    string Title,
    string Glyph,
    Func<FrameworkElement> CreateView)
{
    /// <summary>
    /// Значок вкладки (глиф, векторная фигура SVG/XAML или картинка PNG/ICO).
    /// Если не задан — используется <see cref="Glyph"/>.
    /// </summary>
    public ModIcon? Icon { get; init; }

    /// <summary>
    /// Позиция вкладки в боковом меню (в том числе до или после любого существующего раздела).
    /// <c>null</c> — внизу меню в группе «Вкладки модов».
    /// </summary>
    public ModTabPlacement? Placement { get; init; }

    /// <summary>Необязательная всплывающая подсказка пункта меню.</summary>
    public string? Tooltip { get; init; }
}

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

    /// <summary>Тёмная ли сейчас тема оформления окна.</summary>
    bool IsDarkTheme { get; }

    /// <summary>Срабатывает при смене темы оформления в окне (в потоке окна).</summary>
    event Action? ThemeChanged;

    /// <summary>Регистрирует вкладку мода в боковом меню (в любое место, включая между существующими).</summary>
    void RegisterTab(ModTab tab);

    /// <summary>Показывает или скрывает акцентную точку-индикатор у вкладки этого мода в боковом меню.</summary>
    void SetTabBadge(string tabId, bool shown);

    /// <summary>Добавляет компактную кнопку-действие мода в боковое меню.</summary>
    void RegisterRailButton(ModRailButton button);

    /// <summary>Добавляет плитку быстрого действия на вкладку «Главная».</summary>
    void RegisterHomeAction(ModHomeAction action);

    /// <summary>Добавляет пункт в контекстное меню значка в трее.</summary>
    void RegisterTrayItem(ModTrayItem item);

    /// <summary>Добавляет задачу в поиск «Что сделать?» (<c>Ctrl+K</c>).</summary>
    void RegisterSearchTask(ModSearchTask task);

    /// <summary>Добавляет раздел с проверками мода на вкладку «Диагностика».</summary>
    void RegisterDoctorCheck(string sectionTitle, Func<IReadOnlyList<ModDoctorItem>> check);

    /// <summary>Регистрирует обработчик правки JSON-конфига <c>sing-box</c> перед запуском туннеля.</summary>
    void RegisterSingBoxHook(Action<SingBoxHookContext> hook);

    /// <summary>
    /// Регистрирует поставщик локального SOCKS5-выхода туннеля (для модов собственных протоколов).
    /// Если поставщик возвращает <c>null</c>, выход в данный момент выключен или не настроен.
    /// </summary>
    void RegisterTunnelExit(Func<ModTunnelExit?> provider)
    {
    }

    /// <summary>
    /// Регистрирует собственную схему ключей (<c>scheme://…</c>) для вкладки «VPN» («Отдельные ключи»).
    /// Ключи можно добавлять через «+ Добавить» / Ctrl+V / QR-код и выбирать вручную,
    /// не запуская параллельный клиент, пока выбран другой VPN.
    /// </summary>
    void RegisterProtocol(ModProtocolHandler handler)
    {
    }

    /// <summary>
    /// Добавляет ключ в папку «Отдельные ключи» на вкладке «VPN» (и включает её в работу).
    /// </summary>
    bool AddVpnKey(string rawKey, out string message)
    {
        message = "Не поддерживается этой версией хоста.";
        return false;
    }

    /// <summary>
    /// Возвращает сохранённые в «Отдельных ключах» ключи указанной схемы (например, <c>"myproto"</c>).
    /// </summary>
    IReadOnlyList<string> GetVpnKeys(string scheme) => [];

    /// <summary>
    /// Регистрирует пользовательский DNS-резолвер для вкладки «DNS» (раздел «От модов»).
    /// Поддерживает как локальные DNS-прокси (<c>127.0.0.1:port</c> по UDP/TCP),
    /// так и внешние серверы DoH / DoT / DoQ / DoH3.
    /// </summary>
    void RegisterDnsResolver(ModDnsResolver resolver)
    {
    }

    /// <summary>
    /// Регистрирует внешний процесс-службу под присмотр супервизора (<c>--supervisor</c>).
    /// Для правки аргументов <c>winws2</c> и фоновых задач реализуйте <see cref="ISupervisorMod"/>
    /// с флагом <c>"runInSupervisor": true</c> в <c>mod.json</c>.
    /// </summary>
    void RegisterSupervisorService(ModProcessServiceSpec service);

    /// <summary>
    /// Снимает ранее зарегистрированную этим модом службу супервизора по её имени.
    /// Удобно вызывать из <see cref="ModDnsResolver.OnPrepareActive"/> или
    /// <see cref="ModProtocolHandler.OnPrepareActiveKeys"/>, когда мод не выбран в работу.
    /// </summary>
    void UnregisterSupervisorService(string serviceName)
    {
    }

    /// <summary>Пишет сообщение в журнал NetZapret с пометкой мода.</summary>
    void Log(string message);

    /// <summary>Переключает главное окно на указанный раздел (встроенный или вкладку мода).</summary>
    void OpenSection(string sectionKey);

    /// <summary>Показывает всплывающее предложение перезапустить движки (если они запущены).</summary>
    void OfferEnginesRestart(string reason);

    /// <summary>
    /// Полный фасад чтения, диагностики, тестирования сети, A/B/A-тестов
    /// и управления NetZapret (без доступа к секретам и ключам VPN).
    /// Возвращает <c>null</c> на старых версиях хоста.
    /// </summary>
    IModAutomation? Automation => null;

    /// <summary>
    /// Регистрирует действие мода для автоматизации (например, для вызова из MCP-мода
    /// ИИ-агентом: проверка домена в AdBlock, добавление исключения и т. п.).
    /// </summary>
    void RegisterAutomationAction(ModAutomationAction action)
    {
    }

    /// <summary>
    /// Сообщает хосту, что этому моду нужен DNS-движок <c>sing-box</c> даже в режиме «Десинк»
    /// без VPN (например, для DNS-фильтрации AdBlock через <see cref="RegisterSingBoxHook"/>).
    /// </summary>
    void SetNeedsDnsEngine(bool required)
    {
    }

    /// <summary>
    /// Возвращает HTTP-прокси работающего туннеля (<c>health-in</c>), если туннель активен,
    /// либо <c>null</c> — для резервного скачивания списков при недоступности прямой сети.
    /// </summary>
    System.Net.IWebProxy? GetTunnelProxy() => null;

    /// <summary>
    /// Фасад разбора прокси-ссылок/подписок, проверки серверов через временный <c>sing-box</c>
    /// и управления собственной локальной подпиской мода на вкладке «VPN».
    /// Возвращает <c>null</c> на старых версиях хоста.
    /// </summary>
    IModProxyTools? ProxyTools => null;
}
