using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Programs;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Zapret;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>Часть сервиса и её маршрут.</summary>
/// <remarks>
/// Извещает об изменениях (13.10): карточки «Маршрутов» с тех пор не
/// виртуализированы, и подгруженный значок или пин обновляют строку на месте —
/// прежде каждый значок пересобирал весь список, а это теперь секунда.
/// </remarks>
public sealed record PartRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }

    /// <summary>Имя из списка: по нему берётся значок и ищет поиск.</summary>
    public string? Example { get; init; }

    /// <summary>Полный путь к файлу списка; <c>null</c> — ссылки «список» нет.</summary>
    public string? ListPath { get; init; }

    /// <remarks>
    /// У своего домена ссылка есть и без файла: нажатие предлагает его
    /// завести. Сам файл не заводится (владелец, 26.09) — см. OwnLists.
    /// </remarks>
    /// <remarks>
    /// Без файла кнопка предлагает файл завести (OfferList) — у своего домена
    /// и, с 13.10, своего адреса или подсети: свой список держит и адреса.
    /// У старого правила по программе заводить нечего. Скрыта, а не убрана —
    /// пин не уезжает влево.
    /// </remarks>
    public Visibility ListShown =>
        ListPath is not null
        || (Own && (Key.StartsWith(RouteKeys.Own + "|", StringComparison.Ordinal)
            || Key.StartsWith(RouteKeys.Subnet + "|", StringComparison.Ordinal)))
            ? Visibility.Visible
            : Visibility.Hidden;

    /// <summary>Подсказка кнопки списка: открыть файл или, у своего домена без файла, завести его.</summary>
    public string ListHint => ListPath is { } path ? $"Открыть список в Блокноте: {path}" : "Завести файл списка — к нему можно дописать другие имена";

    /// <summary>
    /// Настоящее имя из списка — на нём проверяются рецепты.
    /// </summary>
    /// <remarks>
    /// Название части в заголовок годится, а в пробу нет: «Текст и вход»
    /// не разрешается, и проверка отвечала бы «не помогает» на всё подряд.
    /// </remarks>
    public string? Probe { get; init; }
    /// <summary>
    /// Куда идёт часть, словами.
    /// </summary>
    /// <remarks>
    /// Задаётся при сборке, но переписывается для прибитых: пометка про пин
    /// проставляется позже, когда прочитан hosts, и «напрямую» к тому моменту
    /// уже посчитано.
    /// </remarks>
    public required string Mode { get; set; }

    /// <summary>
    /// Подсказка к подписи пути: выбранный рецепт по имени и его шаги.
    /// </summary>
    /// <remarks>
    /// Подпись называет приёмы («десинк: hostfakesplit + multidisorder»), а имя
    /// рецепта («Выбрано вручную: valheim») с 15.10 живёт здесь. Прежде у своего
    /// домена оно стояло в первой подписи, а та не шире 240 точек: у владельца
    /// от него оставалось «Выбрано вручную: v…», и рецепт не было видно нигде.
    /// </remarks>
    public string? ModeTip { get; init; }

    public string ModeHint => string.IsNullOrEmpty(DnsTip)
        ? (ModeTip ?? Mode)
        : (ModeTip ?? Mode) + "\n" + DnsTip;

    /// <summary>Ключ персонального DNS правила (<c>dns:</c> в <c>rules.user.yaml</c>); <c>null</c> — по режиму.</summary>
    public string? DnsKey { get; set; }

    /// <summary>Краткая подпись персонального DNS в строке маршрута.</summary>
    public string? DnsBadge { get; set; }

    /// <summary>Подробная подсказка персонального DNS при наведении.</summary>
    public string? DnsTip { get; set; }

    /// <summary>Временно ли отключён персональный DNS правила настройкой «Игнорировать DNS в маршрутах».</summary>
    public bool DnsIgnored { get; set; }

    /// <summary>Прозрачность метки персонального DNS (приглушена при <see cref="DnsIgnored"/>).</summary>
    public double DnsBadgeOpacity => DnsIgnored ? 0.55 : 1.0;

    /// <summary>Перечёркивание текста метки персонального DNS при <see cref="DnsIgnored"/>.</summary>
    public TextDecorationCollection? DnsTextDecorations => DnsIgnored ? TextDecorations.Strikethrough : null;

    /// <summary>Видимость метки персонального DNS в строке маршрута.</summary>
    public Visibility DnsShown => !string.IsNullOrEmpty(DnsBadge) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Имя выбранного рецепта — для поиска; <c>null</c> — своего рецепта нет.</summary>
    public string? Recipe { get; init; }

    /// <summary>Выбранный UDP- или игровой рецепт программы; <c>null</c> — по пресету.</summary>
    public string? UdpRecipe { get; init; }

    /// <summary>
    /// Куда идёт часть, одним словом — для шапки папки.
    /// </summary>
    /// <remarks>
    /// Без приёма: «десинк», а не «десинк: hostfakesplit_multi». Приём
    /// назван в строке самой части. В шапке он делил одну дорогу на столько
    /// групп, сколько у сервиса разных приёмов, и итог Discord не влезал
    /// в строку (владелец, 01.10: «уже по конкретным маршрутам пиши»).
    /// По маршруту на момент сборки, как и <see cref="Mode"/>: шапка
    /// пересобирается вместе с разделом, а не по выбору в списке.
    /// </remarks>
    public string Route => Special != RouteSpecial.None ? RouteSpecials.Title(Special) : Applied switch
    {
        0 => HasPin ? "прибит в hosts" : "напрямую",
        1 => "десинк",
        Off => "выключено",
        _ => "VPN",
    };

    /// <summary>Номер пункта «выключено» в списке маршрутов (<see cref="RoutingRule.Off"/>).</summary>
    public const int Off = 3;

    private static readonly PropertyChangedEventArgs ColorChangedArgs = new(nameof(Color));
    private Brush _color = Brushes.Transparent;

    public string? ColorKey { get; init; }

    public required Brush Color
    {
        get => _color;
        init => _color = value;
    }

    internal void RefreshTheme()
    {
        if (ColorKey is not { Length: > 0 } key || Application.Current?.TryFindResource(key) is not Brush brush)
            return;

        if (ReferenceEquals(_color, brush))
            return;

        _color = brush;
        PropertyChanged?.Invoke(this, ColorChangedArgs);
    }
    /// <summary>
    /// Что выбрано в списке.
    /// </summary>
    /// <remarks>
    /// Пишется привязкой: SelectedIndex связывается в обе стороны по
    /// умолчанию, и WPF кладёт сюда новое значение ещё до того, как сработает
    /// обработчик выбора.
    /// </remarks>
    public required int Choice { get; set; }

    /// <summary>
    /// Маршрут на момент сборки строки.
    /// </summary>
    /// <remarks>
    /// Отдельно от <see cref="Choice"/> именно потому, что тот меняется
    /// привязкой раньше обработчика: сверка с ним показывала бы, что выбор
    /// совпал с прежним, всегда и для любого выбора. Так и вышло —
    /// уведомление о перезапуске перестало появляться вовсе.
    /// </remarks>
    public required int Applied { get; init; }
    public required bool CanRoute { get; init; }
    public required string Letter { get; init; }

    /// <summary>Прибито ли в hosts хоть одно имя этой части.</summary>
    public bool HasPin
    {
        get => _hasPin;
        set
        {
            _hasPin = value;
            Changed();
        }
    }

    private bool _hasPin;

    /// <summary>Адресную часть прибить нечем: hosts понимает только имена.</summary>
    public required bool CanPin { get; init; }

    /// <summary>
    /// Это свой домен — его можно убрать.
    /// </summary>
    /// <remarks>
    /// У каталожной части убирать нечего: она не добавлена человеком
    /// и никуда не денется. Ей меняют маршрут, а не существование.
    /// </remarks>
    public bool Own { get; init; }

    private static readonly PropertyChangedEventArgs IconChangedArgs = new(nameof(Icon));
    private static readonly PropertyChangedEventArgs IconShownChangedArgs = new(nameof(IconShown));
    private static readonly PropertyChangedEventArgs LetterShownChangedArgs = new(nameof(LetterShown));

    public BitmapSource? Icon
    {
        get => _icon;
        set
        {
            if (ReferenceEquals(_icon, value))
                return;

            _icon = value;

            var handler = PropertyChanged;
            if (handler is null)
                return;

            handler(this, IconChangedArgs);
            handler(this, IconShownChangedArgs);
            handler(this, LetterShownChangedArgs);
        }
    }

    private BitmapSource? _icon;

    public Visibility IconShown => Icon is null ? Visibility.Collapsed : Visibility.Visible;

    public Visibility LetterShown => Icon is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Поле слева от значка — под ширину колонки со стрелкой.
    /// </summary>
    /// <remarks>
    /// Внутри карточки, а не полем самой карточки. Сдвинув карточку, мы
    /// выровняли значки, но укоротили строку: у папки она шла во всю ширину,
    /// а у сервиса без стрелки кончалась на те же двадцать четыре раньше.
    /// Вложенным частям сдвиг карточки как раз нужен — он и показывает
    /// вложенность, — а строке верхнего уровня нужно только поле внутри.
    /// </remarks>
    /// <summary>Папка по каталогу; <c>null</c> — маршрут сам по себе.</summary>
    /// <remarks>
    /// Человек может переложить маршрут в другую папку или вынуть его
    /// (RouteFolders, владелец 13.10), и «Вернуть на место» возвращает сюда.
    /// </remarks>
    public string? HomeFolder { get; init; }

    /// <summary>Папка, в которой маршрут показан сейчас; <c>null</c> — вне папки.</summary>
    public string? Folder { get; init; }

    /// <summary>Можно ли перекладывать: маршруты программы живут в её папке.</summary>
    public bool Movable { get; init; } = true;

    public Visibility MoreShown => Movable ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Выбранный путь словом — на кнопке выбора (макет владельца 13.10).</summary>
    public string RouteLabel => Special != RouteSpecial.None ? RouteSpecials.Title(Special) : Choice switch
    {
        0 => "напрямую",
        1 => "десинк",
        Off => "выключено",
        _ => PoolName is { } pool ? $"VPN · {pool}" : "через VPN",
    };

    /// <summary>Пул серверов, в который ведёт маршрут «через VPN»; <c>null</c> — пул по умолчанию.</summary>
    public string? PoolId { get; set; }

    /// <summary>Имя пула — на кнопке пути и в подписи.</summary>
    public string? PoolName { get; set; }

    /// <summary>Особый путь своего правила (<see cref="RouteSpecial"/>) — на кнопке пути вместо режима.</summary>
    public RouteSpecial Special { get; set; }

    /// <summary>Чей пин записан у особого пути.</summary>
    public string? SpecialPin { get; set; }

    /// <summary>Сколько имён записано у пина посредника.</summary>
    public int SpecialNames { get; set; }

    /// <summary>
    /// Место пустой папки в порядке, а не маршрут: у пустой, заведённой
    /// человеком папки маршрутов нет, а место в списке и перетаскивание нужны.
    /// </summary>
    public bool Placeholder { get; init; }

    /// <summary>Путь задан своим правилом — его можно сбросить «по умолчанию».</summary>
    public bool Explicit { get; init; }

    /// <summary>Путь без своего правила словом («десинк»); <c>null</c> — у маршрута нет умолчания (свой).</summary>
    public string? DefaultLabel { get; init; }

    /// <summary>Ручка перетаскивания — у того, что можно тянуть.</summary>
    public Visibility GripShown => Movable ? Visibility.Visible : Visibility.Hidden;
}

/// <summary>Строка таблицы порядка вычисления.</summary>
public sealed record RuleRow(
    string Ordinal,
    string Kind,
    string Value,
    string Mode,
    string Server,
    Brush Color)
{
    /// <summary>Номер в rules.user.yaml; -1 — правило не наше, не таскается.</summary>
    public int UserIndex { get; init; } = -1;

    /// <summary>Группа движка: переставлять имеет смысл только внутри неё.</summary>
    public int Tier { get; init; }

    public MatchKind MatchKind { get; init; }

    public RuleSource Source { get; init; } = RuleSource.Base;

    public RoutingMode RawMode { get; init; } = RoutingMode.Direct;

    public string? RawServer { get; init; }

    public string? RawRecipe { get; init; }

    public string? RawDns { get; init; }

    /// <summary>Краткая подпись DNS для колонки «DNS» («—» по умолчанию).</summary>
    public string Dns { get; init; } = "—";

    /// <summary>Цвет подписи DNS (приглушённый для «—», акцентный для заданного).</summary>
    public Brush? DnsColor { get; init; }

    public bool IsDefaultRow { get; init; }

    public bool Movable => UserIndex >= 0;

    public Visibility GripShown => Movable ? Visibility.Visible : Visibility.Hidden;

    /// <summary>Можно ли менять режим прямо в таблице (свои и базовые правила, кроме системных и default).</summary>
    public bool CanEditMode => !IsDefaultRow && Source is RuleSource.User or RuleSource.Base;

    /// <summary>Можно ли выбрать пул/сервер прямо в таблице.</summary>
    public bool CanEditServer => CanEditMode && RawMode == RoutingMode.Proxy;

    /// <summary>Можно ли выбрать точечный DNS прямо в таблице (домены и списки доменов).</summary>
    public bool CanEditDns => CanEditMode && MatchKind is MatchKind.Domain or MatchKind.HostList;

    /// <summary>Текст предупреждения о перекрытии приоритета или взаимном цикле; <c>null</c> — конфликта нет.</summary>
    public string? ConflictReason { get; init; }

    public bool HasConflict => !string.IsNullOrEmpty(ConflictReason);

    public Visibility ConflictShown => HasConflict ? Visibility.Visible : Visibility.Collapsed;

    public Brush? ConflictBrush { get; init; }

    public string ValueTip => HasConflict ? $"{Value}\n\n{ConflictReason}" : Value;
}

/// <summary>Выбирает лёгкий шаблон карточки для одиночного маршрута и отдельные шаблоны для папок.</summary>
public sealed class RouteCardTemplateSelector : DataTemplateSelector
{
    public DataTemplate? SingleRouteTemplate { get; set; }
    public DataTemplate? FolderTemplate { get; set; }
    public DataTemplate? ProgramFolderTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object? item, DependencyObject container) => item switch
    {
        ServiceRow { Single: true } => SingleRouteTemplate,
        ServiceRow { Program: not null } => ProgramFolderTemplate,
        ServiceRow => FolderTemplate,
        _ => base.SelectTemplate(item, container),
    };
}

/// <summary>
/// Сервис со своими частями — папка.
/// </summary>
/// <remarks>
/// Свёрнутая по умолчанию: частей под сорок, и одной стеной их не окинуть
/// взглядом. Но заголовок говорит и в свёрнутом виде — сколько частей и куда
/// они идут, — иначе сворачивание прячет ровно то, ради чего раздел открывают.
/// </remarks>
public sealed record ServiceRow(string Name, IReadOnlyList<PartRow> Parts) : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs IconChangedArgs = new(nameof(Icon));
    private static readonly PropertyChangedEventArgs IconShownChangedArgs = new(nameof(IconShown));
    private static readonly PropertyChangedEventArgs LetterShownChangedArgs = new(nameof(LetterShown));
    private static readonly PropertyChangedEventArgs AutoFillChangedArgs = new(nameof(AutoFill));
    private static readonly PropertyChangedEventArgs OpenChangedArgs = new(nameof(Open));
    private static readonly PropertyChangedEventArgs PartsShownChangedArgs = new(nameof(PartsShown));
    private static readonly PropertyChangedEventArgs EmptyShownChangedArgs = new(nameof(EmptyShown));
    private static readonly PropertyChangedEventArgs AddShownChangedArgs = new(nameof(AddShown));
    private static readonly PropertyChangedEventArgs ChevronAngleChangedArgs = new(nameof(ChevronAngle));

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Перечитать все привязки карточки: раскрытие, фильтрация.</summary>
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    /// <summary>Точечно обновить только значок шапки папки без пересчёта ShownParts и Subtitle.</summary>
    public void NotifyIconChanged()
    {
        var handler = PropertyChanged;
        if (handler is null)
            return;

        handler(this, IconChangedArgs);
        handler(this, IconShownChangedArgs);
        handler(this, LetterShownChangedArgs);
    }

    /// <summary>Единственная часть для одиночной карточки без вложенного ItemsControl.</summary>
    public PartRow? FirstPart => Parts.Count > 0 ? Parts[0] : null;

    public bool Open
    {
        get => _open;
        set
        {
            if (_open == value)
                return;

            _open = value;
            var handler = PropertyChanged;
            if (handler is null)
                return;

            // Обновляем только свойства, зависящие от раскрытия папки — без пересчёта Summary и Color.
            handler(this, OpenChangedArgs);
            handler(this, PartsShownChangedArgs);
            handler(this, EmptyShownChangedArgs);
            handler(this, AddShownChangedArgs);
            handler(this, ChevronAngleChangedArgs);
        }
    }

    private bool _open;

    private IReadOnlyList<PartRow>? _narrowed;

    /// <summary>
    /// Маршруты на экране: при поиске и отборе — найденные, иначе все.
    /// </summary>
    /// <remarks>
    /// Поиск сужает ту же карточку, а не подменяет её копией (13.10): копии
    /// при сбросе поиска пересоздавали все сто карточек — 1,15 с на замере.
    /// </remarks>
    public IReadOnlyList<PartRow> ShownParts => _narrowed ?? Parts;

    private bool _forced;
    private bool _hidden;

    /// <summary>Сузить до найденного; <c>null</c> — показать всё. Найденное раскрыто.</summary>
    /// <remarks>
    /// Ничего не найдено — карточка скрывается, но строки свои держит; найдено
    /// всё — список строк прежний. Подменяется он, только когда найдена часть:
    /// иначе при сбросе поиска строились бы заново строки всех карточек
    /// (0,7 с на замере 13.10).
    /// </remarks>
    public void Narrow(IReadOnlyList<PartRow>? found)
    {
        bool hidden = found is { Count: 0 };
        bool forced = found is { Count: > 0 };
        var narrowed = found is null || hidden || found.Count == Parts.Count ? null : found;

        if (narrowed is not null && _narrowed is not null && narrowed.SequenceEqual(_narrowed))
            narrowed = _narrowed;

        if (hidden == _hidden && forced == _forced && ReferenceEquals(narrowed, _narrowed))
            return;

        _hidden = hidden;
        _forced = forced;
        _narrowed = narrowed;
        Refresh();
    }

    /// <summary>Карточка скрыта: поиск в ней ничего не нашёл.</summary>
    public Visibility CardShown => _hidden ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Сколько маршрутов найдено поиском и отбором (у скрытой — ноль).</summary>
    public int Found => _hidden ? 0 : ShownParts.Count;

    private bool Expanded => Open || _forced;

    /// <summary>
    /// Всё, что видно на карточке, одной строкой — чтобы при пересборке оставить
    /// прежнюю карточку, если в ней ничего не поменялось.
    /// </summary>
    /// <remarks>
    /// Значок не входит: его подгружают позже, и у оставленной карточки он уже есть.
    /// </remarks>
    internal string Signature() => string.Join('',
        new[] { Name, Label ?? string.Empty, IsFolder.ToString(), Program ?? string.Empty, AutoFill.ToString(), Made.ToString(), string.Join(',', Keys) }
            .Concat(Parts.Select(p => string.Join('',
                p.Key, p.Title, p.Detail, p.Mode, p.ModeTip ?? string.Empty, p.Choice, p.Applied, p.HasPin, p.CanRoute, p.CanPin, p.Movable, p.Own, p.Explicit, p.DefaultLabel ?? string.Empty,
                p.ListPath ?? string.Empty, p.Folder ?? string.Empty, p.HomeFolder ?? string.Empty, p.Probe ?? string.Empty,
                p.Recipe ?? string.Empty, p.UdpRecipe ?? string.Empty, p.PoolId ?? string.Empty, p.DnsKey ?? string.Empty, p.DnsBadge ?? string.Empty, p.DnsIgnored, p.Special, p.SpecialPin ?? string.Empty, p.SpecialNames,
                (p.Color as SolidColorBrush)?.Color.ToString() ?? string.Empty, p.Letter))));

    /// <summary>
    /// Папка, даже если маршрут в ней остался один.
    /// </summary>
    /// <remarks>
    /// Из YouTube вынули три маршрута из четырёх — оставшийся всё равно
    /// лежит в папке YouTube, и без шапки его имя («Интерфейс») ни о чём
    /// бы не говорило.
    /// </remarks>
    public bool IsFolder { get; init; }

    /// <summary>Папка программы (ProgramRoutes, 13.10); <c>null</c> — не программа.</summary>
    public string? Program { get; init; }

    /// <summary>Пополняется ли маршрут программы по наблюдению.</summary>
    public bool AutoFill
    {
        get => _autoFill;
        set
        {
            if (_autoFill == value)
                return;

            _autoFill = value;
            PropertyChanged?.Invoke(this, AutoFillChangedArgs);
        }
    }

    private bool _autoFill;

    /// <summary>Имя папки на экране; переименованная хранит прежнее в <see cref="Name"/>.</summary>
    public string? Label { get; init; }

    public string Shown => Label ?? Name;

    /// <summary>
    /// Все ключи папки, и место пустой тоже, — от них считается перетаскивание.
    /// </summary>
    /// <remarks>
    /// Отдельно от <see cref="Parts"/>: поиск оставляет в папке только
    /// найденные маршруты, а переносить надо её целиком.
    /// </remarks>
    public IReadOnlyList<string> Keys { get; init; } = [];

    /// <summary>Заведённая человеком папка: её можно переименовать и удалить, пустая не исчезает.</summary>
    public bool Made { get; init; }

    /// <summary>Пустая папка: в ней пока нет маршрутов.</summary>
    public Visibility EmptyShown => IsFolder && Open && !_forced && Parts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>«+ Добавить маршрут в эту папку» — у раскрытой папки, кроме программ.</summary>
    public Visibility AddShown => IsFolder && Open && !_forced && Program is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Под именем папки: сколько маршрутов и куда идут.</summary>
    public string Subtitle => Parts.Count == 0 ? "пусто" : $"{Count} · {Summary}";

    public string AutoFillHint =>
        "Автопополнение: пока программа запущена, идёт «Наблюдение», и всё, что она открывает, дописывается — "
        + "имена в «Домены», сети /24 в «Адреса». Закрылась — наблюдение через полминуты останавливается. "
        + "Маршруты сами не включаются: путь выбираете вы.";

    /// <summary>
    /// Разворачивать нечего: часть одна, и она же вся строка.
    /// </summary>
    /// <remarks>
    /// Папка вокруг единственной части обещает содержимое, которого нет:
    /// раскрыл — а внутри то же самое имя, только названное «Всё». Такие
    /// показываются одной строкой без шапки и без стрелки, а имя сервиса
    /// переходит в саму строку.
    /// </remarks>
    public bool Single => !IsFolder && Parts.Count == 1;

    public Visibility PartsShown =>
        (Single || Expanded) && ShownParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Отступ строк слева — ровно под ширину колонки со стрелкой.
    /// </summary>
    /// <remarks>
    /// Одинаковый и у вложенных, и у одиночных, и это выравнивает значки
    /// по всему списку в одну линию. У папки перед значком стоит стрелка
    /// и сдвигает его вправо; у сервиса без стрелки значок прижимался
    /// к краю, и список шёл зигзагом.
    ///
    /// Вложенность при этом не теряется: карточка части начинается на те же
    /// двадцать четыре правее карточки папки, и видно её по самой карточке,
    /// а не по сдвигу значка внутри неё.
    /// </remarks>
    /// <summary>
    /// Значок сервиса — тот же, что у первой его части.
    /// </summary>
    /// <remarks>
    /// Шапка без значка выходила ниже строки с ним, и список шёл ступеньками:
    /// у папки одна высота, у одиночного сервиса другая. Взять первый значок
    /// честно — части одного сервиса живут на одном домене, и картинка у них
    /// общая.
    /// </remarks>
    public BitmapSource? Icon => Parts.Count > 0 ? Parts[0].Icon : null;

    public string Letter => Parts.Count > 0 ? Parts[0].Letter : "·";

    public Visibility IconShown => Icon is null || Made ? Visibility.Collapsed : Visibility.Visible;

    public Visibility LetterShown => Icon is null && !Made ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Значок папки — у заведённой человеком: своего сайта у неё нет.</summary>
    public Visibility FolderGlyphShown => Made ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Поворот значка раскрытия.
    /// </summary>
    /// <remarks>
    /// Угол, а не знак: стрелка рисуется фигурой — см. <see cref="Chevrons"/>.
    /// </remarks>
    public double ChevronAngle => Chevrons.Angle(Expanded);

    public string Count => Parts.Count + " " + Ending(Parts.Count);

    /// <summary>Куда идут части: одним словом, если все одинаково.</summary>
    /// <remarks>Без приёмов десинка — см. <see cref="PartRow.Route"/>.</remarks>
    public string Summary
    {
        get
        {
            var modes = Parts
                .GroupBy(p => p.Route)
                .OrderByDescending(g => g.Count())
                .ToList();

            return modes.Count switch
            {
                0 => string.Empty,
                1 => "всё " + modes[0].Key,
                _ => string.Join(" · ", modes.Select(g => $"{g.Count()} {g.Key}")),
            };
        }
    }

    /// <summary>Цвет итога; при расхождении — приглушённый, чтобы не выдавать одну часть за весь сервис.</summary>
    public Brush Color =>
        Parts.Select(p => p.Route).Distinct().Count() == 1 && Parts.Count > 0
            ? Parts[0].Color
            : (Brush)Application.Current.FindResource("Muted");

    internal void RefreshTheme()
    {
        foreach (var part in Parts)
            part.RefreshTheme();

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Color)));
    }

    private static string Ending(int count) => Ru.Plural(count, "маршрут", "маршрута", "маршрутов");
}

/// <summary>Своё доменное правило.</summary>
/// <summary>
/// Сервисы и их маршруты.
/// </summary>
/// <remarks>
/// <para>
/// Ценность в том, что части одного сервиса расходятся: у Discord голос
/// ломается иначе, чем переписка, и лечится иначе. Поэтому строка на часть,
/// а не на сервис.
/// </para>
/// <para>
/// Читается и пишется через те же <see cref="ServiceRouting"/>
/// и <see cref="UserRulesFile"/>, что у консоли, — файл правил один, и меню
/// увидит тот же выбор.
/// </para>
/// </remarks>
public partial class RoutesView : UserControl, IConfigRefreshable
{
    void IConfigRefreshable.RefreshFromConfig() => Reload();
    private CancellationTokenSource? _icons;
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(120) };

    /// <summary>Пока идёт первичное заполнение, выбор в списках не считается выбором человека.</summary>
    private bool _filling;

    /// <summary>Пользовательские правила текущей сборки строк (подгружаются в фоне через ReadAll).</summary>
    private UserRulesFile _own = UserRulesFile.Empty();

    /// <summary>Действующий пресет — по нему и видно, что будет с именем.</summary>
    private ZapretPreset? _preset;

    /// <summary>Его списки, прочитанные один раз.</summary>
    private PresetZones? _zones;

    private string? _zapretRoot;

    public RoutesView()
    {
        InitializeComponent();

        // Список, вставленный в поле поиска, — в окно «Добавить списком» (RoutesView.List).
        DataObject.AddPastingHandler(Search, OnSearchPaste);

        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            if (!IsLoaded)
                return;

            Filter(refreshList: false);
        };

        // По показу, а не по Loaded: с 21.10 уход из раздела его прячет, а не
        // отцепляет (Shared), и Loaded приходит один раз. Перечитать надо при
        // каждом возвращении — правила могли поменять в другом разделе или в nz.
        Loaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;
            ApplyPendingSearch();
        };

        Unloaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;

            // Таймер останавливаем, но SearchPending остаётся: отбор применится при возврате.
            _searchDebounce.Stop();
        };

        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                ApplyPendingSearch();
                Reload();
            }
            else
            {
                // Прерываем и подгрузку значков, и порционную достройку карточек,
                // и таймер/маркер перетаскивания на скрытой вкладке.
                _searchDebounce.Stop();
                StopHover();
                ClearMark();
                _fill++;
                CancelSafely(Interlocked.Exchange(ref _icons, null));
            }
        };
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        foreach (var service in _all)
            service.RefreshTheme();
    }

    /// <summary>Собирает строки из прочитанного (<see cref="ReadAll"/>) — в потоке окна.</summary>
    private void Apply(RoutesData data, string? statusBefore)
    {
        _filling = true;

        try
        {
            var settings = data.Settings;
            var zapretRoot = data.ZapretRoot;
            var userRules = data.Rules;

            // Те же правила держим под рукой при сборке строк: по ним
            // подписывается выбранный рецепт.
            _own = userRules;
            _zapretRoot = zapretRoot;

            // И пресет: без него «десинк» в списке не отличить от «десинк,
            // но пресет об этом имени не знает и не сделает ничего».
            _preset = data.Preset;
            _zones = data.Zones;
            _providers = data.Providers;

            var engine = data.Engine;
            var problems = data.Problems;

            // Маршруты по порядку, с папкой каталога: перекладка человека
            // (RouteFolders, 13.10) раскладывает их поверх.
            var placed = new List<(string? Folder, string Key, PartRow Part)>();

            // Заведённые папки и программы — первыми по умолчанию: их заводит
            // сам человек, и новую папку надо видеть сразу.
            placed.AddRange(settings.MadeFolders.Select(name => ((string?)name, FolderPlace(name), new PartRow
            {
                Key = FolderPlace(name),
                Title = name,
                Detail = string.Empty,
                Mode = string.Empty,
                Color = Brushes.Transparent,
                Choice = 0,
                Applied = 0,
                CanRoute = false,
                CanPin = false,
                Letter = string.Empty,
                Movable = false,
                Placeholder = true,
                HomeFolder = name,
                Folder = name,
            })));

            placed.AddRange(ProgramParts(settings, userRules, data.ProgramListLines, data.ProgramIconsByKey));

            foreach (var (service, described) in data.Services)
            {
                var parts = described
                    .Select(Row)
                    .ToList();

                if (parts.Count == 0)
                    continue;

                // Полка с разными сервисами раскладывается сразу: человек ищет
                // Signal, а не «мессенджеры», и лишний щелчок стоит между ним
                // и его сервисом. Каждая часть получает свою строку.
                if (service.Grouping)
                {
                    placed.AddRange(parts.Select(p => ((string?)null, p.Key, p)));
                    continue;
                }

                // Сервис из одной части папкой не становится: разворачивать
                // нечего, а стрелка обещает содержимое, которого нет. Имя
                // сервиса переходит в саму строку — часть у таких зовётся
                // «Всё», и это ничего не говорит в общем списке.
                if (parts.Count == 1)
                {
                    placed.Add((null, parts[0].Key, parts[0] with { Title = service.Name }));
                    continue;
                }

                placed.AddRange(parts.Select(p => ((string?)service.Name, p.Key, p with { HomeFolder = service.Name })));
            }

            // Свои домены — в общий список, наравне с каталожными.
            // Решение владельца 20.09: им так же нужны значок, пин и рецепт,
            // а отдельная карточка ничего этого не давала и вдобавок делила
            // список надвое по признаку, который человеку безразличен —
            // по тому, знали мы это имя заранее или нет.
            placed.AddRange(OwnRows(settings, userRules, data.OwnListsInfo, data.ProgramListLines, data.ProgramIconsByKey).Select(p => ((string?)null, p.Key, p)));

            // Порядок человека (перетаскивание) — поверх порядка каталога.
            var ordered = RouteFolders.Order(placed, settings.RouteOrder);
            _keyOrder = ordered.Select(item => item.Key).ToList();

            var services = Arranged(ordered, settings, userRules);

            MarkPins(services, data.Pins, data.PinZones, zapretRoot);
            // Без «Selective Routing» пулов не видно и здесь: маршрут в пул
            // идёт «через VPN» в пул по умолчанию, так его и показываем.
            _pools = settings.SelectiveRouting == true ? settings.Pools : null;
            _dnsProfiles = settings.DnsProfiles;
            MarkPools(services, userRules, _pools ?? []);
            MarkSpecials(services, userRules);
            MarkCustomDns(services, userRules, settings);

            // Раскрытые папки переживают перерисовку. Прежде любое действие
            // внутри папки — пин, свой маршрут, обновление списка — собирало
            // строки заново, и всё захлопывалось: человек выбирал маршрут
            // одной части, а искать следующую приходилось с начала.
            foreach (var service in services)
                service.Open = _open.Contains(service.Name);

            // Неизменившиеся карточки — прежние: Show тогда их не пересоздаёт.
            services = Reuse(services);
            _all = services;

            // Отбор переживает пересборку. Любое действие внутри строки —
            // смена маршрута, пин, выбор рецепта — собирает список заново,
            // и без этого он возвращался целиком: найденное пропадало,
            // и приходилось дописывать пробел в поле, чтобы отбор случился
            // ещё раз.
            // Показывает Filter — одним разом: второй показ подряд достраивал
            // бы порционный первый целиком (Show).
            Filter();

            ShowOwn(userRules, settings);

            // Счёт — только если пока читали, никто не написал в строку своего:
            // чтение теперь в фоне (13.10), и «Записано: …» от смены маршрута
            // появляется раньше, чем пересборка закончится.
            if (Status.Text == statusBefore || problems.Count > 0)
            {
                // В покое строка пустая: счёт «папок и маршрутов» повторял
                // счётчик «Все N» в отборе рядом (08.11). Строкой — только беда
                // и итоги действий.
                Status.Text = problems.Count == 0
                    ? string.Empty
                    : $"Часть списков не нашлась, и эти правила не действуют: {string.Join("; ", problems.Take(3))}";
            }

            ShowOrder(engine, data.ShadowReport);

            ShowShare(data);
            ShowProfiles(data.Profiles);
            StartIcons(services);

            _engine = engine;

            // Пришли сюда щелчком по имени в проверке блокировок — показать его часть.
            // С «Главной» («Сайт не открывается?») — и завести, если части нет.
            if (PendingReveal is { } wanted)
            {
                bool add = PendingRevealAdds;
                PendingReveal = null;
                PendingRevealAdds = false;
                Reveal(wanted, add);
            }
        }
        catch (Exception ex)
        {
            Status.Text = "Правила не читаются: " + ex.GetBaseException().Message;
        }
        finally
        {
            _filling = false;
        }
    }

    private PartRow Row(ServiceRouting.PartStatus part)
    {
        // Ключ несёт и тип, и путь: правило по адресам пишется ipset'ом,
        // по именам — hostlist'ом, и перепутать их значит записать правило,
        // которое не совпадёт ни с чем.
        var kind = part.Part.ByAddress ? RouteKeys.IpSet : RouteKeys.HostList;

        // Без «например …»: вместо примера — ссылка на сам список (владелец,
        // 26.09). Одно имя из списка ничего не говорит о том, что в нём,
        // а у Notion пример «notion.so» и вовсе увёл в сторону: сайт давно
        // живёт на notion.com, которого в списке не было.
        var detail = part.Part.ByAddress
            ? Count(part.DomainCount, "подсеть", "подсети", "подсетей")
            : Count(part.DomainCount, "домен", "домена", "доменов");

        if (!part.Explicit)
            detail += " · по умолчанию";

        var (color, choice) = part.Off ? ("Muted", PartRow.Off) : part.Mode switch
        {
            RoutingMode.Direct => ("Muted", 0),
            RoutingMode.Desync => ("Warn", 1),
            _ => ("Accent", 2),
        };

        var host = (part.Example ?? part.Part.Name).TrimStart('*', '.');

        var mode = Describe(part);
        var recipe = ChosenRecipe(part);
        var udpRecipe = part.Part.ByAddress ? ChosenUdpRecipe(part) : null;
        string? modeTip = null;
        if (recipe is not null && udpRecipe is not null)
        {
            var udpInfo = UdpRecipeCatalog.Find(udpRecipe);
            var udpTip = udpInfo is not null
                ? $"UDP и игры: {udpInfo.Title}\n{udpInfo.What}"
                : $"UDP-рецепт «{udpRecipe}» не найден в каталоге.";
            modeTip = RecipeLabel(recipe).Tip + "\n\n" + udpTip;
        }
        else if (recipe is not null)
        {
            modeTip = RecipeLabel(recipe).Tip;
        }
        else if (udpRecipe is not null)
        {
            var udpInfo = UdpRecipeCatalog.Find(udpRecipe);
            modeTip = udpInfo is not null
                ? $"UDP и игры: {udpInfo.Title}\n{udpInfo.What}"
                : $"UDP-рецепт «{udpRecipe}» не найден в каталоге.";
        }

        return new PartRow
        {
            // Уже загруженный значок ставится сразу. Раздел пересоздаётся при
            // каждом заходе, и без этого он начинал бы с букв, а значки
            // проступали бы заново — при живом кэше в памяти.
            // С диска, если в памяти пусто: после перезапуска памяти нет вовсе,
            // Только из памяти на потоке окна — чтение кэша с диска делает StartIcons в фоне,
            // чтобы открытие «Маршрутов» не тормозило на 80 синхронных чтениях .ico.
            Icon = host.Contains('.') && !IsAddress(host) ? SiteIcons.FromMemory(host) : null,
            Key = RouteKeys.Make(kind, part.Part.List),
            Title = part.Part.Name,

            // Обычно ровно то имя, что лежит в Example: оно
            // взято из самого списка и потому заведомо им покрыто. Каталог
            // может назвать другое, и тогда верить надо ему: запись списка —
            // это зона, а фильтр стоит на имени, и у голоса Discord апекс
            // зоны оказался единственным именем, которое не закрыто.
            Probe = part.Part.ByAddress ? null : (part.Part.Probe ?? host),

            Detail = detail,
            Example = part.Example?.TrimStart('*', '.'),
            ListPath = ListFile(part.Part.List),

            // Чем именно пойдёт часть — прямо в подписи маршрута. «Десинк»
            // сам по себе не говорит ничего: решает пресет, и решить он может
            // в том числе «не знаю такого имени».
            Mode = mode,
            ModeTip = modeTip,
            Recipe = recipe,
            UdpRecipe = udpRecipe,

            ColorKey = color,
            Color = (Brush)Application.Current.FindResource(color),
            Choice = choice,
            Applied = choice,

            // Адресные части значка не получают: у них нет имени, у которого
            // его можно было бы спросить.
            Letter = host.Length > 0 ? host[..1].ToUpperInvariant() : "·",
            CanRoute = true,

            // Адресную часть прибить нечем: hosts понимает только имена,
            // а подсеть в него не записать.
            // У большого перечня (реестр блокировок, 15.10) пина быть не может
            // осмысленно, а сверка пинов со 117 тысячами зон шла бы на каждом
            // обновлении раздела.
            CanPin = !part.Part.ByAddress && !part.Part.Bulk,

            Explicit = part.Explicit,
            DefaultLabel = part.DescribeDefault(),
        };
    }

    /// <summary>
    /// Догружает значки сайтов, не задерживая показ.
    /// </summary>
    /// <remarks>
    /// Список появляется сразу с буквами, значки приезжают по одному.
    /// Ждать сети, чтобы показать то, что уже посчитано, значило бы менять
    /// полминуты человеческого времени на картинки.
    /// </remarks>
    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void StartIcons(IReadOnlyList<ServiceRow> services)
    {
        var icons = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _icons, icons));

        var token = icons.Token;

        // Значок сервиса ставится частям сразу, до сети: при возврате в раздел
        // он уже в памяти, и мигания «буквы, потом картинки» не будет.
        foreach (var service in services)
            LendServiceIcon(service);

        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var service in services)
                {
                    foreach (var part in service.Parts)
                    {
                        if (token.IsCancellationRequested)
                            return;

                        var host = Host(part);

                        // Про что уже спрашивали, того не спрашиваем: значок либо
                        // проставлен при сборке строки, либо его нет вовсе.
                        if (host is null || SiteIcons.Known(host))
                            continue;

                        var icon = await SiteIcons.ForAsync(host, token);

                        if (icon is null || token.IsCancellationRequested)
                            continue;

                        var capturedPart = part;
                        var capturedService = service;
                        var capturedIcon = icon;

                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (token.IsCancellationRequested)
                                return;

                            capturedPart.Icon = capturedIcon;
                            capturedService.NotifyIconChanged();
                        });
                    }

                    if (token.IsCancellationRequested)
                        return;

                    var doneService = service;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!token.IsCancellationRequested && LendServiceIcon(doneService))
                            doneService.NotifyIconChanged();
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.CompareExchange(ref _icons, null, icons);
                icons.Dispose();
            }
        });
    }

    /// <summary>Краткая подпись порядка вычисления — для окна «Настройки маршрутов».</summary>
    private string _orderSummary = string.Empty;

    /// <summary>
    /// Обновляет сводку порядка вычисления правил; сама таблица открывается отдельным окном из «Настроек маршрутов».
    /// </summary>
    private RouteShadowReport _shadowReport = RouteShadowReport.Empty;

    private IReadOnlyDictionary<string, int> _evaluationRanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    private void ShowOrder(RuleEngine engine, RouteShadowReport? shadow = null)
    {
        var ruleSet = engine.RuleSet;
        var report = shadow ?? RouteShadowReport.Empty;
        _orderSummary = report.HasConflicts
            ? $"Правил: {ruleSet.Rules.Count} · перекрытий: {report.Conflicts.Count}"
            : $"Правил: {ruleSet.Rules.Count}";

        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ruleSet.Rules.Count; i++)
        {
            var r = ruleSet.Rules[i];
            var key = r.Match switch
            {
                MatchKind.Process => RouteKeys.Make(RouteKeys.Program, r.Value),
                MatchKind.Domain => RouteKeys.Make(RouteKeys.Own, r.Value),
                MatchKind.Ip => RouteKeys.Make(RouteKeys.Subnet, r.Value),
                MatchKind.IpSet => RouteKeys.Make(RouteKeys.IpSet, r.Value),
                MatchKind.HostList when OwnLists.IsOwn(r.Value) => RouteKeys.Make(RouteKeys.Own, r.Value),
                MatchKind.HostList => RouteKeys.Make(RouteKeys.HostList, r.Value),
                _ => null,
            };

            if (key is not null)
                ranks.TryAdd(key, i);
        }

        _evaluationRanks = ranks;
    }

    private void OnOpenOrderFromBanner(object sender, RoutedEventArgs e)
    {
        new RouteOrderWindow(_engine, () =>
        {
            Reload();
            this.Offer("Порядок правил изменён");
        })
        {
            Owner = Window.GetWindow(this),
        }.ShowDialog();
    }

    private void OnAutoFixShadowOrder(object sender, RoutedEventArgs e)
    {
        if (_engine is null)
            return;

        try
        {
            var file = UserRulesFile.Load();
            var fix = RouteShadowing.FixOrder(file, _engine.RuleSet);

            if (fix.MovedCount == 0)
            {
                Status.Text = fix.Cycles.Count > 0
                    ? "Взаимный конфликт списков нельзя развести автоматически — откройте «Порядок…» и разделите пересекающиеся домены."
                    : "Переставлять нечего: оставшиеся перекрытия — межслойные или дубли доменов.";
                return;
            }

            file.Save();
            Reload();

            var tail = fix.RemainingConflicts.Count > 0
                ? $" Осталось нерешаемых перестановкой: {fix.RemainingConflicts.Count}."
                : string.Empty;
            Status.Text = $"Автопочинка: переставлено правил {fix.MovedCount}.{tail} Применится при следующем запуске движков.";
            this.Offer("Порядок правил исправлен");
        }
        catch (Exception ex)
        {
            Status.Text = "Автопочинка не удалась: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Отдаёт частям без своего значка значок сервиса.
    /// </summary>
    /// <remarks>
    /// У раздачи и превью своего значка нет и не будет: <c>googlevideo.com</c>
    /// и <c>i.ytimg.com</c> его не отдают, у Discord и Telegram то же самое
    /// с их вспомогательными именами. Буква рядом с красным значком YouTube
    /// говорит, будто это разные вещи, — а это один сервис, разложенный
    /// по частям.
    /// </remarks>
    private static bool LendServiceIcon(ServiceRow service)
    {
        var own = service.Parts.FirstOrDefault(p => p.Icon is not null)?.Icon;

        if (own is null)
            return false;

        var lent = false;

        foreach (var part in service.Parts.Where(p => p.Icon is null))
        {
            part.Icon = own;
            lent = true;
        }

        return lent;
    }

    private static string? Host(PartRow part)
    {
        // Из поля, а не разбором подписи: «например …» из подписи ушло,
        // и разбор молча оставил бы все части без значков.
        if (part.Example is not { } host || !host.Contains('.'))
            return null;

        // У подсети значка нет и быть не может: значок берут у сайта, а сайт
        // узнают по имени. Прежде такие имена спрашивались наравне со всеми,
        // и в кэше оседали пустышки вроде «104.244.42.0_24.ico» — по одному
        // сетевому запросу на каждую впустую.
        return IsAddress(host) ? null : host;
    }

    /// <summary>Похоже ли на адрес или подсеть, а не на имя.</summary>
    private static bool IsAddress(string host)
    {
        var address = host.Split('/')[0];

        return System.Net.IPAddress.TryParse(address, out _);
    }

    /// <summary>
    /// Отмечает части, чьи имена прибиты в hosts.
    /// </summary>
    /// <remarks>
    /// Файл читается один раз на весь раздел, а не на каждую часть: их под
    /// семьдесят, а hosts у людей вырастает до тысяч строк.
    /// </remarks>
    /// <param name="pins">Прибитые имена из hosts — прочитаны в фоне.</param>
    /// <param name="known">Зоны строк, прочитанные в фоне; чего нет — дочитывается здесь.</param>
    /// <summary>Пулы серверов, заведённые на вкладке VPN, — для окна пути; <c>null</c> — «Selective Routing» выключен.</summary>
    private IReadOnlyList<ServerPool>? _pools;
    private IReadOnlyList<DnsProfile>? _dnsProfiles;

    /// <summary>
    /// Маршрут «через VPN» в свой пул — пул назван на кнопке пути и в подписи
    /// (идеи №6, 19.10). Без этого «через VPN» в пул «Россия» и в пул
    /// по умолчанию выглядели бы одинаково.
    /// </summary>
    private static void MarkPools(IReadOnlyList<ServiceRow> services, UserRulesFile rules, IReadOnlyList<ServerPool> pools)
    {
        if (pools.Count == 0)
            return;

        foreach (var part in services.SelectMany(s => s.Parts).Where(p => p.Applied == 2))
        {
            if (RouteKeys.Parse(part.Key) is not var (kind, value))
                continue;

            var match = RouteKeys.MatchOf(kind, value);
            var entry = rules.Entries.FirstOrDefault(e => e.Match == match && e.Matches(value));

            if (entry is not { Off: false, Mode: RoutingMode.Proxy }
                || ServerPools.Find(pools, ServerPools.IdOf(entry.Server)) is not { } pool)
            {
                continue;
            }

            part.PoolId = pool.Id;
            part.PoolName = pool.Name;
            part.Mode += $" · пул «{pool.Name}»";
        }
    }

    /// <summary>
    /// Особые пути (пин сервиса, пин посредника, TG Proxy) — подписью и на кнопке пути.
    /// </summary>
    private static void MarkSpecials(IReadOnlyList<ServiceRow> services, UserRulesFile rules)
    {
        if (!rules.Entries.Any(e => e.Special != RouteSpecial.None))
            return;

        foreach (var part in services.SelectMany(s => s.Parts))
        {
            if (RouteKeys.Parse(part.Key) is not var (kind, value))
                continue;

            var match = RouteKeys.MatchOf(kind, value);
            var entry = rules.Entries.FirstOrDefault(e => e.Match == match && e.Matches(value));

            if (entry is not { Off: false, Enabled: true } || entry.Special == RouteSpecial.None)
                continue;

            part.Special = entry.Special;
            part.SpecialPin = entry.Pin;
            part.SpecialNames = entry.PinHosts.Count;
            part.Mode = RouteSpecials.Describe(entry.Special, entry.Pin)
                + (entry.Recipe is { } recipe ? $" · рецепт {recipe}" : string.Empty);
        }
    }

    /// <summary>
    /// Персональный DNS маршрута (<c>dns:</c> в <c>rules.user.yaml</c>) — отдельной меткой в строке.
    /// </summary>
    internal static void MarkCustomDns(IReadOnlyList<ServiceRow> services, UserRulesFile rules, AppSettings settings)
    {
        if (!rules.Entries.Any(e => !string.IsNullOrWhiteSpace(e.Dns) && e.Enabled && !e.Off))
            return;

        foreach (var part in services.SelectMany(s => s.Parts))
        {
            if (RouteKeys.Parse(part.Key) is not var (kind, value))
                continue;

            var match = RouteKeys.MatchOf(kind, value);
            var entry = rules.Entries.FirstOrDefault(e => e.Match == match && e.Matches(value));

            if (entry is not { Off: false, Enabled: true } || string.IsNullOrWhiteSpace(entry.Dns))
                continue;

            part.DnsKey = entry.Dns;
            part.DnsIgnored = settings.IgnoreRouteDns;
            part.DnsBadge = "DNS: " + DnsProfiles.DescribeRuleDns(entry.Dns, settings.DnsProfiles, DnsPath.ProviderName, compact: true);
            var dnsTip = "DNS для этого маршрута: " + DnsProfiles.DescribeRuleDns(entry.Dns, settings.DnsProfiles, DnsPath.ProviderName, compact: false);
            part.DnsTip = settings.IgnoreRouteDns
                ? dnsTip + "\nВременно отключено настройкой «Игнорировать DNS в маршрутах» на вкладке DNS."
                : dnsTip;
        }
    }

    private static void MarkPins(
        IReadOnlyList<ServiceRow> services,
        IReadOnlyList<string> pins,
        IReadOnlyDictionary<string, IReadOnlyList<string>> known,
        string? zapretRoot)
    {
        if (pins.Count == 0)
            return;

        foreach (var part in services.SelectMany(s => s.Parts).Where(p => p.CanPin))
        {
            var zones = known.TryGetValue(part.Key, out var read) ? read : RouteKeys.Zones(part.Key, zapretRoot);

            part.HasPin = pins.Any(name => Covers(zones, name));

            // Прибитое имя, идущее напрямую, так и называется. «Напрямую»
            // здесь недоговаривает: адрес выбран руками, а не резолвером,
            // и когда он однажды протухнет, искать причину будут где угодно,
            // только не в hosts.
            if (part.HasPin && part.Choice == 0)
                part.Mode = "прибит в hosts";
        }
    }

    /// <summary>
    /// Свои домены — строками общего списка.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Каждый своей строкой без папки: частей у него нет, разворачивать
    /// нечего. Устроен он так же, как одиночный сервис из каталога, и это
    /// не сходство ради сходства — от этого ему и достаются даром значок
    /// сайта, кнопка пина, выбор маршрута и окно рецептов.
    /// </para>
    /// <para>
    /// Ключ начинается с <c>own</c>. Значение — само правило
    /// <c>*.example.com</c>, либо путь своего списка, если человек его завёл
    /// ссылкой «список» (<see cref="OwnLists"/>, 26.09). По ключу
    /// обработчики узнают, что строка своя: её можно убрать, и убирается
    /// она вместе с файлом.
    /// </para>
    /// </remarks>
    private IReadOnlyList<PartRow> OwnRows(
        AppSettings settings,
        UserRulesFile userRules,
        IReadOnlyDictionary<string, (IReadOnlyList<string> Zones, int AddressCount)> ownListsInfo,
        IReadOnlyDictionary<string, IReadOnlyList<string>> programListLines,
        IReadOnlyDictionary<string, BitmapSource?> programIcons)
    {
        var rows = new List<PartRow>();

        // Списки программ — тоже свои, но показываются в папке программы (ProgramRows).
        foreach (var entry in userRules.Entries.Where(e =>
            e.Match == MatchKind.Domain
            || (e.Match == MatchKind.HostList && OwnLists.IsOwn(e.Value) && !ProgramRoutes.IsProgramList(e.Value))))
        {
            var listed = entry.Match == MatchKind.HostList;
            IReadOnlyList<string> zones;
            int addresses;

            if (listed)
            {
                if (ownListsInfo.TryGetValue(entry.Value, out var info))
                {
                    zones = info.Zones;
                    addresses = info.AddressCount;
                }
                else
                {
                    zones = [];
                    addresses = 0;
                }
            }
            else
            {
                zones = [entry.Value.TrimStart('*', '.')];
                addresses = 0;
            }

            var count = zones.Count;

            // У списка заголовок — его название, а имя для значка и проб —
            // первое из файла: название человек выбирал сам, и сайтом оно
            // быть не обязано.
            var title = listed ? OwnLists.NameOf(entry.Value) : entry.Value.TrimStart('*', '.');
            var domain = listed ? zones.FirstOrDefault() ?? title : title;

            var (color, choice) = entry.Off ? ("Muted", PartRow.Off) : entry.Mode switch
            {
                RoutingMode.Direct => ("Muted", 0),
                RoutingMode.Desync => ("Warn", 1),
                _ => ("Accent", 2),
            };

            // Рецепт называется в подписи пути, как у маршрутов каталога:
            // выбранный однажды, он иначе пропадал бы из виду, и понять, чем
            // чинится имя, можно было бы только заглянув в yaml.
            var (mode, tip) = entry.Off
                ? ("выключено — правило не действует", null)
                : entry.Mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(entry.Recipe)
                    ? RecipeLabel(entry.Recipe)
                    : (Describe(entry.Mode), (string?)null);

            var part = new PartRow
            {
                Icon = SiteIcons.FromMemory(domain),
                Key = "own|" + entry.Value,
                Title = title,
                Probe = domain,

                Detail = listed
                    ? "свой список · " + Count(count, "домен", "домена", "доменов")
                        + (addresses > 0 ? " · " + Count(addresses, "адрес", "адреса", "адресов") : string.Empty)
                    : "свой домен",

                Example = domain,

                // У домена без файла ссылка тоже есть — она предлагает файл
                // завести (OnOpenList); у списка — открывает его.
                ListPath = listed ? ListFile(entry.Value) : null,

                Mode = mode,
                ModeTip = tip,
                Recipe = tip is null ? null : entry.Recipe,
                ColorKey = color,
                Color = (Brush)Application.Current.FindResource(color),
                Choice = choice,
                Applied = choice,
                CanRoute = true,
                CanPin = true,
                Own = true,
                Letter = domain.Length > 0 ? domain[..1].ToUpperInvariant() : "·",
            };

            rows.Add(part);
        }

        // Свои программы — единое правило по имени процесса (17.12: --applist в winws2
        // и process_path_regex в sing-box; в «Гибриде» при «Через VPN» — выборочный захват
        // через набранные ETW списки программы без полного перехвата TUN).
        foreach (var entry in userRules.Entries.Where(e => e.Match == MatchKind.Process))
        {
            var (color, choice) = entry.Off ? ("Muted", PartRow.Off) : entry.Mode switch
            {
                RoutingMode.Direct => ("Muted", 0),
                RoutingMode.Desync => ("Warn", 1),
                _ => ("Accent", 2),
            };

            var udpInfo = !entry.Off && entry.Mode == RoutingMode.Desync
                ? UdpRecipeCatalog.Find(entry.UdpRecipe)
                : null;
            bool hasUdpText = !entry.Off && entry.Mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(entry.UdpRecipe);

            string mode;
            string? tip;

            if (entry.Off)
            {
                (mode, tip) = ("выключено — правило не действует", null);
            }
            else if (entry.Mode == RoutingMode.Desync)
            {
                bool hasTcp = !string.IsNullOrWhiteSpace(entry.Recipe);
                var (tcpLabel, tcpTip) = hasTcp ? RecipeLabel(entry.Recipe!) : ("десинк — по пресету", null);
                var udpShort = udpInfo?.ShortTitle ?? entry.UdpRecipe?.Trim();
                var udpTip = udpInfo is not null
                    ? $"UDP и игры: {udpInfo.Title}\n{udpInfo.What}"
                    : hasUdpText
                        ? $"UDP-рецепт «{entry.UdpRecipe}» не найден в каталоге."
                        : null;

                if (hasTcp && hasUdpText)
                {
                    mode = $"{tcpLabel} · {udpShort}";
                    tip = tcpTip is null ? udpTip : tcpTip + "\n\n" + udpTip;
                }
                else if (hasUdpText)
                {
                    mode = $"десинк: {udpShort}";
                    tip = udpTip;
                }
                else
                {
                    (mode, tip) = (tcpLabel, tcpTip);
                }
            }
            else if (entry.Mode == RoutingMode.Direct)
            {
                (mode, tip) = (Describe(entry.Mode), "Мимо VPN и мимо десинка (winws2 --applist, весь TCP и UDP).");
            }
            else if (settings.Mode == OperatingMode.Selective)
            {
                int domainsCount = programListLines.GetValueOrDefault(ProgramRoutes.DomainsPath(entry.Value))?.Count ?? 0;
                int addressesCount = programListLines.GetValueOrDefault(ProgramRoutes.AddressesPath(entry.Value))?.Count ?? 0;
                bool autoFill = ProgramRoutes.IsAutoFillEnabled(settings, entry.Value);

                var proxyTip = domainsCount == 0 && addressesCount == 0
                    ? autoFill
                        ? "Гибридный захват в VPN: списки пока пусты — запустите программу, автопополнение ETW соберёт домены и сети."
                        : "Гибридный захват в VPN: списки пусты, автопополнение ETW выключено."
                    : $"Гибридный захват в VPN ({Count(domainsCount, "домен", "домена", "доменов")}, {Count(addressesCount, "сеть", "сети", "сетей")})"
                        + (autoFill ? "; автопополнение ETW включено." : ".");
                (mode, tip) = (Describe(entry.Mode), proxyTip);
            }
            else
            {
                (mode, tip) = (Describe(entry.Mode), "Весь трафик программы идёт через VPN нативно по процессу.");
            }

            // Короткая подпись слева (у Detail MaxWidth=240), подробности — в Mode и подсказке при наведении.
            string detail;
            if (!entry.Off && entry.Mode == RoutingMode.Proxy && settings.Mode == OperatingMode.Selective)
            {
                int domainsCount = programListLines.GetValueOrDefault(ProgramRoutes.DomainsPath(entry.Value))?.Count ?? 0;
                int addressesCount = programListLines.GetValueOrDefault(ProgramRoutes.AddressesPath(entry.Value))?.Count ?? 0;
                bool autoFill = ProgramRoutes.IsAutoFillEnabled(settings, entry.Value);

                detail = domainsCount == 0 && addressesCount == 0
                    ? autoFill ? "программа · ETW" : "программа"
                    : $"программа · {Count(domainsCount, "домен", "домена", "доменов")}, {Count(addressesCount, "сеть", "сети", "сетей")}";
            }
            else
            {
                detail = "программа";
            }

            var part = new PartRow
            {
                Key = RouteKeys.Make(RouteKeys.Program, entry.Value),
                Title = entry.Value,
                Detail = detail,
                Mode = mode,
                ModeTip = tip,
                Recipe = !entry.Off && entry.Mode == RoutingMode.Desync ? entry.Recipe : null,
                UdpRecipe = !entry.Off && entry.Mode == RoutingMode.Desync ? entry.UdpRecipe : null,
                ColorKey = color,
                Color = (Brush)Application.Current.FindResource(color),
                Choice = choice,
                Applied = choice,
                CanRoute = true,
                CanPin = false,
                Own = true,
                Letter = entry.Value.Length > 0 ? entry.Value[..1].ToUpperInvariant() : "·",
                Icon = programIcons.GetValueOrDefault(entry.Value),
            };

            rows.Add(part);
        }

        // Свои подсети и адреса — правило ip (12.10). Пина и рецепта нет:
        // имени у них нет, рецепт десинка выбирается по имени в TLS.
        foreach (var entry in userRules.Entries.Where(e => e.Match == MatchKind.Ip))
        {
            var (color, choice) = entry.Off ? ("Muted", PartRow.Off) : entry.Mode switch
            {
                RoutingMode.Direct => ("Muted", 0),
                RoutingMode.Desync => ("Warn", 1),
                _ => ("Accent", 2),
            };

            var part = new PartRow
            {
                Key = RouteKeys.Make(RouteKeys.Subnet, entry.Value),
                Title = entry.Value,
                Detail = entry.Value.Contains('/') ? "своя подсеть" : "свой адрес",
                Example = entry.Value,
                Mode = entry.Off ? "выключено — правило не действует" : Describe(entry.Mode),
                ColorKey = color,
                Color = (Brush)Application.Current.FindResource(color),
                Choice = choice,
                Applied = choice,
                CanRoute = true,
                CanPin = false,
                Own = true,
                Letter = "#",
            };

            rows.Add(part);
        }

        return rows;
    }

    /// <summary>
    /// Маршруты по папкам — с перекладкой человека (<see cref="RouteFolders"/>).
    /// </summary>
    /// <remarks>
    /// Вынутый из папки маршрут несёт её имя в заголовке: «Видеопоток» сам
    /// по себе ни о чём не говорит, «YouTube · Видеопоток» — говорит. То же
    /// у переложенного в чужую папку.
    /// </remarks>
    /// <remarks>
    /// Папка программы — только её «Домены» и «Адреса»: перекладка в неё
    /// и из неё не действует, иначе выключатель пополнения в шапке стоял бы
    /// над чужими маршрутами.
    /// </remarks>
    private static List<ServiceRow> Arranged(
        IReadOnlyList<(string? Folder, string Key, PartRow Part)> placed,
        AppSettings settings,
        UserRulesFile userRules)
    {
        var processRules = userRules.Entries
            .Where(e => e.Match == MatchKind.Process)
            .Select(e => e.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var programs = settings.ProgramRoutes
            .Where(p => !processRules.Contains(p.Program) && ProgramRoutes.HasLegacyLists(userRules.Entries, p.Program))
            .ToDictionary(p => p.Program, StringComparer.OrdinalIgnoreCase);
        var fixedKeys = placed.Where(p => !p.Part.Movable).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var moved = settings.RouteFolders
            .Where(m => !fixedKeys.Contains(m.Key) && !programs.ContainsKey(m.Value.Trim()))
            .ToDictionary(m => m.Key, m => m.Value, StringComparer.Ordinal);

        var rows = new List<ServiceRow>();
        var made = settings.MadeFolders.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? Label(string folder) => settings.FolderLabels.TryGetValue(folder, out var label) ? label : null;

        foreach (var (folder, all) in RouteFolders.Arrange(placed, moved))
        {
            var keys = all.Select(p => p.Key).ToList();
            var parts = all.Where(p => !p.Placeholder).ToList();

            if (folder is not null && programs.TryGetValue(folder, out var program))
            {
                rows.Add(new ServiceRow(folder, parts)
                {
                    IsFolder = true,
                    Program = program.Program,
                    AutoFill = program.AutoFill,
                    Keys = keys,
                });

                continue;
            }

            string Title(PartRow part) =>
                part.HomeFolder is { } home && !string.Equals(home, folder, StringComparison.OrdinalIgnoreCase)
                    ? $"{Label(home) ?? home} · {part.Title}"
                    : part.Title;

            if (folder is null)
            {
                var single = parts[0] with { Title = Title(parts[0]), Folder = null };
                rows.Add(new ServiceRow(single.Title, [single]) { Keys = keys });
                continue;
            }

            rows.Add(new ServiceRow(folder, parts.Select(p => p with { Title = Title(p), Folder = folder }).ToList())
            {
                IsFolder = true,
                Keys = keys,
                Label = Label(folder),
                Made = made.Contains(folder),
            });
        }

        return rows;
    }

    /// <summary>
    /// Папки программ: «Домены» и «Адреса» (<see cref="ProgramRoutes"/>, 13.10).
    /// </summary>
    /// <summary>Ключ места пустой папки в порядке.</summary>
    private static string FolderPlace(string folder) => RouteFolders.Place(folder);

    private IEnumerable<(string? Folder, string Key, PartRow Part)> ProgramParts(
        AppSettings settings,
        UserRulesFile userRules,
        IReadOnlyDictionary<string, IReadOnlyList<string>> programListLines,
        IReadOnlyDictionary<string, BitmapSource?> programIcons)
    {
        // Старые папки из двух списков показываются только для смешанных папок,
        // оставшихся после миграции (без единого правила MatchKind.Process).
        var processRules = userRules.Entries
            .Where(e => e.Match == MatchKind.Process)
            .Select(e => e.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var program in settings.ProgramRoutes)
        {
            if (processRules.Contains(program.Program) || !ProgramRoutes.HasLegacyLists(userRules.Entries, program.Program))
                continue;

            var icon = programIcons.GetValueOrDefault(program.Program);

            foreach (var domains in new[] { true, false })
            {
                var list = domains ? ProgramRoutes.DomainsPath(program.Program) : ProgramRoutes.AddressesPath(program.Program);
                var lines = programListLines.GetValueOrDefault(list) ?? [];
                var part = ProgramPart(program.Program, list, domains, userRules, lines, icon);

                yield return (program.Program, part.Key, part);
            }
        }
    }

    /// <remarks>
    /// Ключ — обычный <c>hostlist|путь</c>: выбор пути, «выключено» и рецепт
    /// работают тем же кодом, что у части сервиса. Рецепт спрашивается
    /// только у доменов — проба нужна по имени, у адресов его нет.
    /// </remarks>
    private PartRow ProgramPart(
        string program,
        string list,
        bool domains,
        UserRulesFile userRules,
        IReadOnlyList<string> lines,
        BitmapSource? icon)
    {
        var entry = userRules.Entries.FirstOrDefault(e => e.Match == MatchKind.HostList && e.Matches(list));
        var first = domains ? lines.FirstOrDefault() : null;

        var (color, choice) = entry is null || entry.Off ? ("Muted", PartRow.Off) : entry.Mode switch
        {
            RoutingMode.Direct => ("Muted", 0),
            RoutingMode.Desync => ("Warn", 1),
            _ => ("Accent", 2),
        };

        var detail = lines.Count == 0
            ? domains ? "пусто — сюда лягут имена, которые открывает программа" : "пусто — сюда лягут сети серверов без имени"
            : (domains ? Count(lines.Count, "домен", "домена", "доменов") : Count(lines.Count, "сеть", "сети", "сетей"))
                + ": " + string.Join(", ", lines.Take(3)) + (lines.Count > 3 ? " …" : string.Empty);

        var (mode, tip) = entry is null || entry.Off
            ? ("выключено — маршрут не действует", null)
            : entry.Mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(entry.Recipe)
                ? RecipeLabel(entry.Recipe)
                : (Describe(entry.Mode), (string?)null);

        return new PartRow
        {
            Key = RouteKeys.Make(RouteKeys.HostList, list),
            Title = domains ? "Домены" : "Адреса",
            Detail = detail,
            Probe = first,
            Example = first,
            ListPath = ListFile(list),
            Mode = mode,
            ModeTip = tip,
            Recipe = tip is null ? null : entry!.Recipe,
            ColorKey = color,
            Color = (Brush)Application.Current.FindResource(color),
            Choice = choice,
            Applied = choice,
            CanRoute = true,
            CanPin = false,
            Movable = false,
            Letter = domains ? "@" : "#",
            Icon = icon,
            HomeFolder = program,
            Folder = program,
        };
    }

    /// <summary>Карточки на экране — меняются по месту (<see cref="Show"/>).</summary>
    private readonly ObservableCollection<ServiceRow> _cards = [];

    /// <summary>
    /// Показывает карточки, трогая только изменившиеся.
    /// </summary>
    /// <remarks>
    /// Новый список вместо прежнего пересоздаёт все карточки — сотня их
    /// без виртуализации стоила 0,8–1,2 с (замер 13.10), и так после каждой
    /// смены пути. Здесь та же карточка остаётся на месте, сдвигается или
    /// уходит, и строится заново только новая.
    /// </remarks>
    private void Show(IReadOnlyList<ServiceRow> rows)
    {
        if (Services.ItemsSource != _cards)
            Services.ItemsSource = _cards;

        // Новый показ отменяет недостроенный прежний: он сам доводит список до нужного.
        int generation = ++_fill;

        var wanted = rows.ToHashSet(ReferenceEqualityComparer.Instance);

        for (int i = _cards.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(_cards[i]))
                _cards.RemoveAt(i);
        }

        // Новые карточки — порциями, и в первый показ, и в любой следующий:
        // сотня карточек разом держала окно ~0,65 с (замер 13.10), а показ
        // заранее прочитанного и следом свежего достраивал бы второй показ
        // целиком. Построенные карточки только двигаются — это дёшево.
        if (Step(rows, FirstCards))
            FillLater(rows, generation);
    }

    /// <summary>
    /// Доводит список до <paramref name="rows"/>, строя не больше <paramref name="budget"/> новых карточек.
    /// </summary>
    /// <returns>Осталось ли что строить.</returns>
    private bool Step(IReadOnlyList<ServiceRow> rows, int budget)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (i < _cards.Count && ReferenceEquals(_cards[i], rows[i]))
                continue;

            int at = -1;

            for (int j = i + 1; j < _cards.Count; j++)
            {
                if (ReferenceEquals(_cards[j], rows[i]))
                {
                    at = j;
                    break;
                }
            }

            if (at >= 0)
            {
                _cards.Move(at, i);
                continue;
            }

            if (budget-- == 0)
                return true;

            _cards.Insert(i, rows[i]);
        }

        return false;
    }

    /// <summary>Сколько карточек строить сразу — свёрнутых хватает на экран владельца (794 точки, две колонки).</summary>
    /// <remarks>
    /// Было 24: эта первая порция — одна раскладка, и она держала окно 0,19–0,34 с
    /// в тесте (13.10). Порция вдвое меньше — вдвое короче замирание.
    /// </remarks>
    private const int FirstCards = 12;

    /// <summary>Сколько достраивать за раз в фоне — каждая порция тоже одна раскладка.</summary>
    private const int LaterCards = 8;

    /// <summary>Номер показа: недостроенный первый показ сверяется с ним и уступает новому.</summary>
    private int _fill;

    private void FillLater(IReadOnlyList<ServiceRow> rows, int generation)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (generation == _fill && Step(rows, LaterCards))
                FillLater(rows, generation);
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Прежние карточки вместо новых, если на них ничего не поменялось (<see cref="ServiceRow.Signature"/>).
    /// </summary>
    private List<ServiceRow> Reuse(List<ServiceRow> fresh)
    {
        var old = new Dictionary<string, ServiceRow>(StringComparer.Ordinal);

        foreach (var row in _all)
            old.TryAdd((row.IsFolder ? "f|" : "r|") + row.Name, row);

        var result = new List<ServiceRow>(fresh.Count);

        foreach (var row in fresh)
        {
            if (old.TryGetValue((row.IsFolder ? "f|" : "r|") + row.Name, out var was) && was.Signature() == row.Signature())
            {
                was.Open = row.Open;
                result.Add(was);
            }
            else
            {
                result.Add(row);
            }
        }

        return result;
    }

    /// <summary>Пути запущенных программ по имени файла — кэш на полминуты, заполняется в фоне (<see cref="ResolveProgramIcons"/>).</summary>
    private static Dictionary<string, string>? _programPaths;

    private static DateTime _programPathsAt;

    /// <summary>
    /// Имя программы из поля: «Fallout76.exe», «C:\Games\x.exe»; <c>null</c> — не программа.
    /// </summary>
    internal static string? ProgramInput(string text)
    {
        var value = text.Trim().Trim('"');

        if (!value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || value.Length <= 4)
            return null;

        // Путь оставляется путём: sing-box различает process_path и process_name.
        return value.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0 ? null : value;
    }


    /// <summary>
    /// Покрывает ли зона части это прибитое имя.
    /// </summary>
    /// <remarks>
    /// По зоне, а не по точному совпадению: списки хранят <c>openai.com</c>,
    /// а прибивается <c>api.openai.com</c>. При точном сравнении кнопка врала
    /// бы «пина нет» над живым пином.
    /// </remarks>
    private static bool Covers(IReadOnlyList<string> zones, string name)
    {
        foreach (var zone in zones)
        {
            if (string.Equals(zone, name, StringComparison.OrdinalIgnoreCase))
                return true;

            int dot = name.Length - zone.Length - 1;
            if (dot > 0 && name[dot] == '.'
                && name.AsSpan(dot + 1).Equals(zone.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Всё, что собрано; поиск отбирает из этого, не перечитывая правила.</summary>
    private IReadOnlyList<ServiceRow> _all = [];

    /// <summary>Какие папки раскрыты. Переживает перерисовку списка.</summary>
    private readonly HashSet<string> _open = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Все ключи маршрутов в показанном порядке — от него считает перетаскивание.</summary>
    private List<string> _keyOrder = [];

    /// <summary>Открывает или закрывает папку.</summary>
    /// <remarks>
    /// Состояние проставляется и отобранной строке, и той, что лежит
    /// в собранном: при поиске это разные объекты, и без второй половины
    /// раскрытая папка захлопывалась бы, стоило очистить строку поиска.
    /// </remarks>
    private void OnFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServiceRow row })
            return;

        // Open уже извещает только эту карточку (ServiceRow.Open -> Refresh):
        // раньше Redraw() дёргал Refresh() на всех ~100 карточках раздела.
        var was = _filling;
        _filling = true;

        try
        {
            bool next = !row.Open;
            row.Open = next;

            foreach (var same in _all)
            {
                if (same.Name == row.Name && !ReferenceEquals(same, row))
                    same.Open = next;
            }

            Remember(row.Name, next);
        }
        finally
        {
            _filling = was;
        }
    }

    /// <summary>Запоминает раскрытую папку, чтобы она пережила перерисовку.</summary>
    private void Remember(string name, bool open)
    {
        if (open)
            _open.Add(name);
        else
            _open.Remove(name);
    }

    /// <summary>Чем раскладывать; подробности — в <see cref="RouteOrder"/>.</summary>
    private RouteOrderBy _order;

    /// <summary>Раскладывает так, как выбрано в настройках маршрутов.</summary>
    private IReadOnlyList<ServiceRow> InChosenOrder(IEnumerable<ServiceRow> rows) =>
        RouteOrder.Apply(rows, _order, _evaluationRanks);

    private bool AreAllFoldersExpanded()
    {
        var folders = _all.Where(s => s.IsFolder).ToList();
        return folders.Count > 0 && folders.All(s => s.Open);
    }

    private bool ToggleAllFolders()
    {
        bool open = !AreAllFoldersExpanded();

        var was = _filling;
        _filling = true;

        try
        {
            foreach (var service in _all)
            {
                if (!service.IsFolder)
                    continue;

                service.Open = open;
                Remember(service.Name, open);
            }
        }
        finally
        {
            _filling = was;
        }

        return open;
    }

    /// <summary>«Настройки маршрутов» — отдельным окном, с сортировкой, папками, порядком вычисления и файлами.</summary>
    private void OnSettings(object sender, RoutedEventArgs e)
    {
        var actions = new RoutesSettingsActions(
            CurrentOrder: _order,
            OnOrderChanged: order =>
            {
                _order = order;
                Filter();
            },
            IsAllExpanded: AreAllFoldersExpanded,
            OnToggleAllFolders: ToggleAllFolders,
            OnCreateFolder: CreateFolder,
            OnReload: Reload,
            OnOpenOrder: owner =>
            {
                new RouteOrderWindow(_engine, () =>
                {
                    Reload();
                    this.Offer("Порядок правил изменён");
                })
                {
                    Owner = owner,
                }.ShowDialog();
            },
            OnSaveRoutes: SaveRoutesFile,
            OnLoadRoutes: owner => _ = LoadRoutesFileAsync(owner),
            OrderSummary: _orderSummary,
            SaveSummary: _saveSummary);

        new RoutesSettingsWindow(actions) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        _searchDebounce.Stop();
        if (string.IsNullOrEmpty(Search.Text))
        {
            Filter(refreshList: false);
        }
        else
        {
            SearchPending = true;
            _searchDebounce.Start();
        }
    }

    /// <summary>В поиске есть текст, ещё не применённый к карточкам (раздел спрятали раньше дебаунса).</summary>
    internal bool SearchPending { get; private set; }

    /// <summary>Применить отложенный отбор при возврате раздела на экран.</summary>
    private void ApplyPendingSearch()
    {
        if (SearchPending)
            Filter(refreshList: false);
    }

    /// <summary>Отбор по маршруту: <c>null</c> — все, иначе <see cref="PartRow.Applied"/> (0 — напрямую, 1 — десинк, 2 — VPN).</summary>
    private int? _route;

    /// <summary>Отбор «Программы»: показывать только правила и папки программ.</summary>
    private bool _programsOnly;

    private static bool IsProgramPart(ServiceRow service, PartRow part) =>
        service.Program is not null
        || part.Key.StartsWith(RouteKeys.Program + "|", StringComparison.Ordinal);

    private void OnRouteFilter(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string;

        if (string.Equals(tag, "programs", StringComparison.Ordinal))
        {
            _programsOnly = true;
            _route = null;
        }
        else
        {
            _programsOnly = false;
            _route = int.TryParse(tag, out var route) ? route : null;
        }

        if (!_programsOnly && _route is null && string.IsNullOrWhiteSpace(Search.Text))
            Status.Text = string.Empty;

        _reveal = null;
        Filter(refreshList: false);
    }

    /// <summary>
    /// Имя, чью часть показать при следующей сборке раздела, — заявка из проверки блокировок.
    /// </summary>
    /// <remarks>
    /// Заявкой, а не вызовом: раздел создаётся заново при переходе и собирает
    /// список после загрузки, а до того показывать нечего.
    /// </remarks>
    public static string? PendingReveal { get; set; }

    /// <summary>
    /// С заявкой <see cref="PendingReveal"/>: части нет — завести имя своим доменом
    /// и показать его.
    /// </summary>
    /// <remarks>
    /// Так приходит поле «Сайт не открывается?» простой «Главной» (11.11): человек
    /// вписал сайт, чтобы что-то с ним сделать, и пустой поиск с предложением
    /// «добавить» был бы лишним шагом. Проверка блокировок и поиск окна этого
    /// не просят — им достаточно показать.
    /// </remarks>
    public static bool PendingRevealAdds { get; set; }

    /// <summary>Движок правил последней сборки — им ищется часть для имени.</summary>
    private RuleEngine? _engine;

    /// <summary>Показ одной части: сервис и ключ части; <c>null</c> — список как обычно.</summary>
    private (string Service, string Key, string Host)? _reveal;

    /// <summary>
    /// Показывает часть, чьё правило решает это имя (владелец, 04.10: «имена
    /// в блокчеке кликабельными, ведущими на их маршрут»).
    /// </summary>
    /// <remarks>
    /// Тем же движком правил, что <c>nz where</c>: первое совпавшее правило —
    /// и та часть, что стоит на его списке, домене или сети. Не попало ни в
    /// одно — имя ставится в поиск: «Маршруты» сами предложат добавить его
    /// своим доменом.
    /// </remarks>
    /// <summary>
    /// Показать часть для имени сейчас — раздел уже на экране (поиск окна, 11.11).
    /// </summary>
    /// <remarks>
    /// Правила ещё не прочитаны — заявкой, как при переходе: часть найдётся,
    /// когда они встанут.
    /// </remarks>
    internal void RevealNow(string host)
    {
        if (_engine is null)
        {
            PendingReveal = host;
            return;
        }

        Reveal(host);
    }

    private void Reveal(string host, bool addMissing = false)
    {
        _route = null;
        _programsOnly = false;
        FilterAll.IsChecked = true;

        if (_engine is not null
            && _engine.Evaluate(NetZapret.Core.Connections.ConnectionEvent.Describe(host)).Rule is { } rule)
        {
            foreach (var service in _all)
            {
                var part = service.Parts.FirstOrDefault(p =>
                    RouteKeys.Parse(p.Key) is (_, var value) && SameValue(value, rule.Value));

                if (part is null)
                    continue;

                _reveal = (service.Name, part.Key, host);
                Search.Text = string.Empty;
                Filter(refreshList: false);
                return;
            }
        }

        _reveal = null;

        if (addMissing && AddOwnDomain(host, reveal: true))
            return;

        Search.Text = host;
    }

    private static bool SameValue(string a, string b) =>
        string.Equals(a.Replace('\\', '/').Trim(), b.Replace('\\', '/').Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Числа на кнопках отбора — частей на каждом маршруте, по всему списку, без поиска.</summary>
    private void ShowRouteCounts()
    {
        int all = 0, vpn = 0, desync = 0, direct = 0, programs = 0;

        for (int i = 0; i < _all.Count; i++)
        {
            var service = _all[i];
            var parts = service.Parts;
            all += parts.Count;

            for (int j = 0; j < parts.Count; j++)
            {
                var part = parts[j];
                switch (part.Applied)
                {
                    case 2: vpn++; break;
                    case 1: desync++; break;
                    case 0: direct++; break;
                }

                if (IsProgramPart(service, part))
                    programs++;
            }
        }

        CountAll.Text = all.ToString();
        CountVpn.Text = vpn.ToString();
        CountDesync.Text = desync.ToString();
        CountDirect.Text = direct.ToString();
        CountPrograms.Text = programs.ToString();
    }

    private bool? _searchToolsBelow;

    /// <summary>Узко — отбор под полем поиска, широко — рядом с ним.</summary>
    private void OnSearchRowSize(object sender, SizeChangedEventArgs e)
    {
        // Кнопки «Добавить» и «Добавить папку» ушли из строки поиска — теперь
        // порог переноса меньше и полю хватает ширины на большинстве окон.
        bool below = e.NewSize.Width < 920;
        if (_searchToolsBelow == below)
            return;

        _searchToolsBelow = below;

        Grid.SetRow(SearchTools, below ? 1 : 0);
        Grid.SetColumn(SearchTools, below ? 0 : 1);
        Grid.SetColumnSpan(SearchTools, below ? 2 : 1);
        SearchTools.Margin = below ? new Thickness(0, 8, 0, 0) : new Thickness(10, 0, 0, 0);
    }

    /// <summary>«в 1 сервисе», «в 21 сервисе», иначе «сервисах».</summary>
    private static string InServices(int count) => Ru.Plural(count, "сервисе", "сервисах", "сервисах");

    private static string RouteWords(int route) => route switch
    {
        0 => "напрямую",
        1 => "на десинке",
        _ => "через VPN",
    };

    /// <summary>Показывает то, что подходит под поиск и под отбор по маршруту.</summary>
    private void Filter(bool refreshList = true)
    {
        SearchPending = false;
        var needle = Search.Text.Trim();
        var query = DomainInput.SearchNeedle(needle);

        if (refreshList || (_cards.Count == 0 && _all.Count > 0))
        {
            ShowRouteCounts();

            // Карточки всегда одни и те же — поиск и отбор только сужают их
            // (ServiceRow.Narrow): подмена копиями пересоздавала весь список.
            Show(InChosenOrder(_all));
        }

        // Показ одной части — пока его не сменили поиском или отбором.
        if (_reveal is { } reveal && needle.Length == 0)
        {
            foreach (var s in _all)
                s.Narrow(s.Name == reveal.Service ? s.Parts.Where(p => p.Key == reveal.Key).ToList() : []);

            var shown = _all.Where(s => s.Found > 0).ToList();

            if (shown.Count > 0)
            {
                AddOffer.Visibility = Visibility.Collapsed;

                var part = shown[0].ShownParts[0];
                Status.Text = $"«{reveal.Host}» решает «{reveal.Service} → {part.Title}»: {part.Mode}. "
                    + "Весь список — кнопкой «Все» или поиском.";
                return;
            }
        }

        _reveal = null;

        if (needle.Length == 0 && _route is null && !_programsOnly)
        {
            AddOffer.Visibility = Visibility.Collapsed;

            foreach (var s in _all)
                s.Narrow(null);

            return;
        }

        // Ищем и по названию сервиса, и по имени части, и по домену из примера:
        // человек помнит «где у меня ютуб» одним из трёх, и заставлять его
        // угадывать нужное — значит сделать поиск бесполезным. Вставленная целиком
        // ссылка приводится к домену (DomainInput.SearchNeedle), чтобы находилось
        // и уже существующее, и только что добавленное правило.
        //
        // Найденное раскрывается само: искали часть, а не папку, и заставлять
        // открывать её вручную значит отдать половину найденного обратно.
        foreach (var s in _all)
        {
            s.Narrow(s.Parts
                .Where(p => query.Length == 0 || Matches(s.Shown, p, query) || Matches(s.Name, p, query))
                .Where(p => (!_programsOnly || IsProgramPart(s, p)) && (_route is null || p.Applied == _route))
                .ToList());
        }

        var found = _all.Where(s => s.Found > 0).ToList();

        // Один отбор, без поиска: предлагать добавить нечего, сказать — сколько.
        if (needle.Length == 0)
        {
            AddOffer.Visibility = Visibility.Collapsed;

            if (_programsOnly)
            {
                Status.Text = found.Count > 0
                    ? $"Программ в маршрутах: {found.Sum(s => s.Found)}."
                    : "Программ в маршрутах пока нет. Нажмите «Добавить» → вкладка «Программа».";
            }
            else
            {
                Status.Text = found.Count > 0
                    ? $"Маршрутов {RouteWords(_route!.Value)}: {found.Sum(s => s.Found)} — в {found.Count} {InServices(found.Count)}."
                    : $"Ничего не идёт {RouteWords(_route!.Value)}.";
            }

            return;
        }

        // Добавить предлагается, только когда искать больше нечего: вписанное
        // похоже на имя сайта, а в списке оно не нашлось ни частью, ни доменом.
        // Нашлось — значит, такое уже есть, и второе правило на него было бы
        // двойником, спорящим с первым.
        var program = found.Count == 0 ? ProgramInput(needle) : null;
        var subnet = found.Count == 0 && program is null ? AddressInput.Normalize(query) : null;
        var domain = found.Count == 0 && program is null && subnet is null ? DomainInput.Normalize(query) : null;

        // Программа с 13.10 — папка из доменов и адресов (ProgramRoutes), а не
        // правило по процессу, снятое 04.10: его и предлагаем.
        AddOffer.Visibility = domain is null && subnet is null && program is null ? Visibility.Collapsed : Visibility.Visible;

        if (program is not null)
            AddOfferText.Text = $"«{program}» — программа. Добавить единое правило (сперва выключено) — работает в VPN и в десинке (--applist).";

        if (domain is not null)
        {
            if (CoveredBy(domain) is var (serviceShown, coverPart))
            {
                var who = string.Equals(serviceShown, coverPart.Title, StringComparison.OrdinalIgnoreCase)
                    ? serviceShown
                    : $"{serviceShown} → {coverPart.Title}";
                AddOfferText.Text = $"«{domain}» уже ведёт «{who}» ({coverPart.RouteLabel}). Добавить отдельным своим доменом — сперва «напрямую», перекроет общий список.";
            }
            else
            {
                AddOfferText.Text = $"«{domain}» в списке нет. Добавить своим доменом — сперва «напрямую», дальше правится в его строке.";
            }
        }

        if (subnet is not null)
            AddOfferText.Text = $"«{subnet}» — {(subnet.Contains('/') ? "подсеть" : "адрес")}. Добавить своим правилом — сперва «напрямую», дальше правится в его строке.";

        Status.Text = found.Count > 0
            ? $"Найдено маршрутов: {found.Sum(s => s.Found)}."
            : domain is null && subnet is null && program is null
                    ? $"По «{query}» ничего нет. Чтобы добавить свой домен, впишите имя сайта, например example.com, или подсеть — 203.0.113.0/24."
                    : string.Empty;
    }

    private (string Service, PartRow Part)? CoveredBy(string host)
    {
        if (_engine is null
            || _engine.Evaluate(NetZapret.Core.Connections.ConnectionEvent.Describe(host)).Rule is not { } rule
            || rule.Source == RuleSource.Fallback)
        {
            return null;
        }

        foreach (var service in _all)
        {
            var part = service.Parts.FirstOrDefault(p =>
                RouteKeys.Parse(p.Key) is (_, var value) && SameValue(value, rule.Value));

            if (part is not null)
                return (service.Shown, part);
        }

        return null;
    }

    private void EnsureDirectVisible()
    {
        if (_programsOnly || (_route is not null && _route != 0))
        {
            _programsOnly = false;
            _route = null;
            FilterAll.IsChecked = true;
        }
    }

    private void SetSearchSilently(string text)
    {
        if (!string.Equals(Search.Text, text, StringComparison.Ordinal))
            Search.Text = text;

        _searchDebounce.Stop();
    }

    private void OnSearchKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            if (_searchDebounce.IsEnabled)
            {
                _searchDebounce.Stop();
                Filter(refreshList: false);
            }

            if (AddOffer.Visibility == Visibility.Visible)
                AddOwn();
        }
    }

    private static bool Matches(string service, PartRow part, string needle) =>
        service.Contains(needle, StringComparison.OrdinalIgnoreCase)
        || part.Title.Contains(needle, StringComparison.OrdinalIgnoreCase)
        || part.Detail.Contains(needle, StringComparison.OrdinalIgnoreCase)
        || (part.Example?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
        || (part.Recipe?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
        || (part.UdpRecipe?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
        || (UdpRecipeCatalog.Find(part.UdpRecipe)?.Title.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
        || (part.DnsKey?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
        || (part.DnsBadge?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
        || (part.DnsTip?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// Предлагает своему домену завести файл списка.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Только по нажатию, не сам (владелец, 26.09): одно имя в двух файлах —
    /// два правила, спорящих о нём. Окно называет списки, где домен уже есть,
    /// до создания.
    /// </para>
    /// <para>
    /// Создав, переводим правило на список на его же месте — с режимом
    /// и рецептом, — и открываем файл: за ним и нажимали.
    /// </para>
    /// </remarks>
    private void OfferList(PartRow row)
    {
        if (RouteKeys.Parse(row.Key) is not (var kind and (RouteKeys.Own or RouteKeys.Subnet), var value) || OwnLists.IsOwn(value))
            return;

        // Свой адрес или подсеть — правило ip; список заводится так же, как
        // у домена: свой список понимает и адреса (AddressInput.Split).
        bool address = kind == RouteKeys.Subnet;
        var match = address ? MatchKind.Ip : MatchKind.Domain;
        var domain = address ? value : value.TrimStart('*', '.');

        var window = new ListNameWindow(domain, address ? [] : ListsCovering(domain), address)
        {
            Owner = Window.GetWindow(this),
        };

        if (window.ShowDialog() != true || window.Chosen is not { } name)
            return;

        try
        {
            var file = UserRulesFile.Load();
            int index = file.Entries.ToList().FindIndex(en => en.Match == match && en.Matches(value));

            if (index < 0)
            {
                Status.Text = $"Правила для {domain} уже нет — перечитываю раздел.";
                Reload();
                return;
            }

            var path = OwnLists.Create(name, [domain]);
            file.ReplaceAt(index, file.Entries[index] with { Match = MatchKind.HostList, Value = path, Recipe = address ? null : file.Entries[index].Recipe });
            file.Save();

            // Ключ строки сменился — папка и место в порядке переходят к новому.
            RenameKey(row.Key, RouteKeys.Make(RouteKeys.Own, path));

            Reload();

            if (ListFile(path) is { } full)
                ShellOpen.OpenInNotepad(full);

            Status.Text = $"Заведён список «{name}» с {domain}. Допишите {(address ? "адреса, подсети или имена" : "имена")} и сохраните — "
                + "применится при следующем запуске движков.";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось завести список: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Списки, где имя уже есть: части сервисов и свои.
    /// </summary>
    /// <remarks>
    /// По зоне, как у пина: список хранит <c>example.com</c>, а спрашивают
    /// и про <c>www.example.com</c>. Совпадение — это будущий спор правил.
    /// </remarks>
    private IReadOnlyList<string> ListsCovering(string domain)
    {
        var found = new List<string>();

        try
        {
            foreach (var service in ServiceCatalog.All)
            {
                // Реестр блокировок (Bulk, 117 тыс. зон) здесь не сканируем на потоке окна.
                foreach (var part in service.Parts.Where(p => !p.ByAddress && !p.Bulk))
                {
                    var zones = RouteKeys.Zones(RouteKeys.Make(RouteKeys.HostList, part.List), _zapretRoot);

                    if (RouteKeys.Covers(zones, domain))
                        found.Add(service.Parts.Count > 1 ? $"{service.Name} · {part.Name}" : service.Name);
                }
            }

            foreach (var entry in _own.Entries.Where(en =>
                en.Match == MatchKind.HostList && OwnLists.IsOwn(en.Value)))
            {
                if (RouteKeys.Covers(RouteKeys.Zones("own|" + entry.Value, _zapretRoot), domain))
                    found.Add($"свой «{OwnLists.NameOf(entry.Value)}»");
            }
        }
        catch (Exception)
        {
            // Не прочиталось — предупреждения не будет, создать всё равно можно.
        }

        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>«1 домен», «3 домена», «12 доменов».</summary>
    private static string Count(int n, string one, string few, string many) =>
        Ru.Count(n, one, few, many);

    /// <summary>Файл списка, если он лежит на диске; <c>null</c> — открывать нечего.</summary>
    /// <remarks>
    /// Относительный путь считается от корня установки: окно при запуске
    /// уходит туда (InstallRoot), и так же его читает загрузчик правил.
    /// </remarks>
    private static string? ListFile(string? list)
    {
        if (string.IsNullOrWhiteSpace(list))
            return null;

        try
        {
            var full = System.IO.Path.GetFullPath(list);
            return System.IO.File.Exists(full) ? full : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Открывает список части в Блокноте — посмотреть и поправить.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Просьба владельца 26.09: вместо «например notion.so» — ссылка
    /// на сам файл. Правка вручную здесь законна: config\lists — наши
    /// списки, текстом, по имени в строке, и программа их не переписывает.
    /// </para>
    /// <para>
    /// Блокнотом, как файл hosts: свой редактор ради текстового списка —
    /// лишнее место, где что-то может разойтись. Правка вступает в силу
    /// при следующем запуске движков: списки читаются при сборке конфига.
    /// </para>
    /// </remarks>
    private void OnOpenList(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PartRow row })
            return;

        if (row.ListPath is not { } path)
        {
            if (row.Own)
                OfferList(row);

            return;
        }

        Status.Text = $"Открыт {System.IO.Path.GetFileName(path)}. Правка применится при следующем запуске движков; "
            + "раздел покажет её, когда откроете его заново.";

        // Запуск через ShellExecuteExW в фоне: по логу сторожа он держал поток окна до 1,9 с.
        ShellOpen.OpenInNotepad(path, this,
            ex => Status.Text = "Не удалось открыть список: " + ex.GetBaseException().Message);
    }

    private void OpenProgramListFile(string program, bool domains)
    {
        try
        {
            ProgramRoutes.EnsureLists(program);
            var relative = domains ? ProgramRoutes.DomainsPath(program) : ProgramRoutes.AddressesPath(program);
            var full = System.IO.Path.GetFullPath(relative);

            Status.Text = $"Открыт {System.IO.Path.GetFileName(full)}. Правка применится при следующем запуске движков.";
            ShellOpen.OpenInNotepad(full, this,
                ex => Status.Text = "Не удалось открыть список: " + ex.GetBaseException().Message);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось открыть список: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Подпись карточки «Свой домен».
    /// </summary>
    /// <remarks>
    /// Списка добавленных карточка больше не держит: с 0.6.3 свои домены
    /// стоят в общем списке ниже. Подпись осталась и говорит, сколько их
    /// и где они, — иначе человек, добавив домен, увидел бы, что карточка
    /// не изменилась, и добавил бы второй раз.
    /// </remarks>
    private void ShowOwn(UserRulesFile userRules, AppSettings settings)
    {
        // Без звёздочки: правило хранится как «*.example.com», но вводил
        // человек «example.com», и показывать ему наше устройство хранения
        // вместо его же имени незачем. В списке ниже они и так без неё.
        // Свои программы — в том же счёте (с 01.10): они стоят в том же
        // списке ниже, и счёт без них говорил бы «своих правил нет» тому,
        // у кого заведена только игра.
        var processRules = userRules.Entries
            .Where(e => e.Match == MatchKind.Process)
            .Select(e => e.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var own = userRules.Entries
            .Where(entry => entry.Match is MatchKind.Domain or MatchKind.Process or MatchKind.Ip
                || (entry.Match == MatchKind.HostList && OwnLists.IsOwn(entry.Value) && !ProgramRoutes.IsProgramList(entry.Value)))
            .Select(entry => entry.Match switch
            {
                MatchKind.Domain => entry.Value.TrimStart('*', '.'),
                MatchKind.Process or MatchKind.Ip => entry.Value,
                _ => OwnLists.NameOf(entry.Value),
            })
            // Оставшиеся старые папки программ — одной строкой счёта, без дубля с MatchKind.Process.
            .Concat(settings.ProgramRoutes
                .Where(p => !processRules.Contains(p.Program) && ProgramRoutes.HasLegacyLists(userRules.Entries, p.Program))
                .Select(p => p.Program))
            .ToList();

        // Без своих правил строки нет: как добавить, говорит подсказка поля поиска.
        OwnSummary.Text = own.Count == 0
            ? string.Empty
            : $"Своих правил: {own.Count} — {string.Join(", ", own.Take(3))}"
              + (own.Count > 3 ? $" и ещё {own.Count - 3}" : string.Empty)
              + ".";

        OwnSummary.Visibility = OwnSummary.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAddOwn(object sender, RoutedEventArgs e) => AddOwn();

    /// <summary>«Добавить» — единое всплывающее окно с вкладками: сайт/список, программа, файл.</summary>
    private void OnAddRule(object sender, RoutedEventArgs e)
    {
        var initialTab = _programsOnly ? RouteAddTab.Program : RouteAddTab.Site;
        OpenAddWindow(initialTab);
    }

    private void OpenAddWindow(RouteAddTab initialTab, string initialText = "", string? folderOverride = null)
    {
        RouteAddWindow window;

        try
        {
            var rules = UserRulesFile.Load();
            var existingPrograms = rules.Entries
                .Where(entry => entry.Match == MatchKind.Process)
                .Select(entry => entry.Value)
                .Concat(AppSettings.Load(AppSettings.DefaultPath).ProgramRoutes.Select(p => p.Program))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            window = new RouteAddWindow(
                initialTab: initialTab,
                initialText: initialText,
                engine: _engine,
                own: rules.Entries,
                folder: folderOverride ?? _addInto,
                reservedFolders: ProgramNames(),
                preset: _preset,
                existingPrograms: existingPrograms)
            {
                Owner = Window.GetWindow(this),
            };
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось открыть окно добавления: " + ex.GetBaseException().Message;
            return;
        }

        if (window.ShowDialog() != true)
            return;

        switch (window.ResultKind)
        {
            case RouteAddKind.Sites when window.SitePlan is { Count: > 0 } plan:
                ApplySiteList(
                    plan,
                    window.SiteMode,
                    window.SiteFolder,
                    window.SiteRecipe,
                    window.SitePrepend,
                    window.SiteAsHostList,
                    window.SiteListName,
                    window.SiteDns);
                break;

            case RouteAddKind.Programs when window.SelectedPrograms.Count > 0:
                AddProgramsBatch(window.SelectedPrograms, window.ProgramMode, window.ProgramUdpRecipe);
                break;

            case RouteAddKind.Bundle when window.FileBundlePlan is { } bundlePlan:
                ApplyBundlePlan(bundlePlan);
                break;

            case RouteAddKind.FullRules when window.FileFullRules is { Count: > 0 } fullRules:
                _ = ApplyFullRulesAsync(fullRules);
                break;
        }
    }

    private void AddProgramsBatch(IReadOnlyList<DiscoveredProgram> programs, RoutingMode mode, string? udpRecipe)
    {
        var added = new List<string>();
        var skipped = new List<string>();

        try
        {
            foreach (var program in programs)
            {
                if (!string.IsNullOrWhiteSpace(program.Path))
                    ProgramIcons.Remember(program.ExeName, program.Path);

                if (ProgramRoutes.AddProcess(
                    program.ExeName,
                    AppSettings.DefaultPath,
                    UserRulesFile.DefaultPath,
                    off: false,
                    mode: mode,
                    udpRecipe: mode == RoutingMode.Desync ? udpRecipe : null))
                {
                    added.Add(program.ExeName);
                }
                else
                {
                    skipped.Add(program.ExeName);
                }
            }

            if (added.Count == 0)
            {
                Status.Text = skipped.Count == 1
                    ? $"«{skipped[0]}» уже есть в маршрутах."
                    : "Выбранные программы уже есть в маршрутах.";
                return;
            }

            Search.Text = string.Empty;
            Reload();

            var pathWord = mode switch
            {
                RoutingMode.Proxy => "через VPN",
                RoutingMode.Desync => "десинк",
                _ => "напрямую",
            };
            var udpNote = mode == RoutingMode.Desync && UdpRecipeCatalog.Find(udpRecipe) is { } udp
                ? $" ({udp.ShortTitle})"
                : string.Empty;

            Status.Text = added.Count == 1
                ? $"Добавлена «{added[0]}» → {pathWord}{udpNote}. Применится при следующем запуске движков."
                : $"Добавлено {Ru.Count(added.Count, "программа", "программы", "программ")} → {pathWord}{udpNote}: "
                    + string.Join(", ", added.Take(4)) + (added.Count > 4 ? $" и ещё {added.Count - 4}" : string.Empty)
                    + ". Применится при следующем запуске движков.";

            this.Offer(added.Count == 1 ? $"Добавлена программа «{added[0]}»" : $"Добавлено программ: {added.Count}");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    private static MenuItem MenuEntry(string glyph, string text, Action act) =>
        ContextMenuItems.Entry(glyph, text, act);

    /// <summary>
    /// Заводит единое правило программы по имени файла (<see cref="MatchKind.Process"/>, 17.12).
    /// </summary>
    /// <remarks>
    /// По имени файла, а не по пути: путь в WindowsApps меняется с каждым обновлением,
    /// а имя файла переживает обновление и одинаково понимается <c>winws2 --applist</c>
    /// и <c>sing-box process_path_regex</c>.
    /// </remarks>
    private void AddProgram(string program)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var userRules = UserRulesFile.Load();

            if (ProgramRoutes.HasLegacyLists(userRules.Entries, program)
                && !userRules.Entries.Any(e => e.Match == MatchKind.Process
                    && string.Equals(e.Value, program, StringComparison.OrdinalIgnoreCase)))
            {
                _open.Add(program);
                Search.Text = program;
                Status.Text = $"«{program}» уже есть — её папка ниже.";
                return;
            }

            if (!ProgramRoutes.AddProcess(program, AppSettings.DefaultPath, UserRulesFile.DefaultPath))
            {
                Search.Text = program;
                Status.Text = $"«{program}» уже есть в маршрутах ниже.";
                return;
            }

            Search.Text = program;
            Reload();

            Status.Text = $"Добавлена «{program}» (выключена). Выберите путь в строке ниже: "
                + "Напрямую, Десинк (с рецептом TCP/UDP или Game Filter) или Через VPN.";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Выключатель автопополнения в шапке папки программы.</summary>
    private void OnAutoFill(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Primitives.ToggleButton { Tag: string program } toggle)
            return;

        bool on = toggle.IsChecked == true;
        var row = toggle.DataContext as ServiceRow;

        try
        {
            ProgramRoutes.SetAutoFill(program, on, AppSettings.DefaultPath);

            if (row is not null)
                row.AutoFill = on;

            Status.Text = !on
                ? $"«{program}»: автопополнение выключено, списки остаются как есть."
                : $"«{program}»: автопополнение включено — пока программа запущена, идёт «Наблюдение», и дописывается всё, что она открывает.";
        }
        catch (Exception ex)
        {
            toggle.IsChecked = !on;
            if (row is not null)
                row.AutoFill = !on;

            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    private void RemoveProgram(string program)
    {
        if (!ConfirmDialog.Ask(
                this,
                "Убрать программу?",
                $"Убрать «{program}» вместе со списками доменов и адресов?",
                "Убрать",
                "Отмена",
                ConfirmTone.Danger,
                destructive: true))
        {
            return;
        }

        try
        {
            ProgramRoutes.Remove(program, AppSettings.DefaultPath, UserRulesFile.DefaultPath);
            Reload();

            Status.Text = $"Убрана «{program}». Применится при следующем запуске движков.";
            this.Offer($"Убран маршрут: {program}");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось убрать: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// «⋯» у маршрута: переложить в папку, вынуть из неё, вернуть на место (владелец 13.10).
    /// </summary>
    /// <remarks>
    /// Перекладка — только вид (<see cref="RouteFolders"/>): правило, его
    /// место в файле и путь маршрута не меняются, перезапуск не нужен.
    /// </remarks>
    private void OnRouteMore(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key } anchor
            || _all.SelectMany(s => s.Parts).FirstOrDefault(p => p.Key == key) is not { } part)
        {
            return;
        }

        // В существующую папку — перетаскиванием: подменю со списком папок
        // наше меню не раскрывает (13.10, «переложить в папку ничего не
        // делает»), а список из двадцати папок в меню и не нужен.
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        menu.Items.Add(MenuEntry("", "В новую папку…", () =>
        {
            var window = new FolderNameWindow($"Новая папка для «{part.Title}»", ProgramNames()) { Owner = Window.GetWindow(this) };

            if (window.ShowDialog() == true && window.Chosen is { } chosen)
                MoveRoute(part, chosen);
        }));

        if (part.Folder is not null)
            menu.Items.Add(MenuEntry("", "Вынуть из папки", () => MoveRoute(part, string.Empty)));

        if (!string.Equals(part.Folder ?? string.Empty, part.HomeFolder ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            menu.Items.Add(MenuEntry("", part.HomeFolder is { } home ? $"Вернуть в «{home}»" : "Вернуть на место",
                () => MoveRoute(part, part.HomeFolder ?? string.Empty)));
        }

        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });
        menu.Items.Add(MenuEntry(string.Empty, "Экспорт…", () => ExportRoute(part)));

        // «убрать» стоял кнопкой в строке; по макету 13.10 строка несёт только путь, пин и «⋯».
        if (part.Own)
        {
            menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });
            menu.Items.Add(MenuEntry(string.Empty, "Убрать маршрут", () => RemoveOwn(part.Key)));
        }

        menu.IsOpen = true;
    }

    private void MoveRoute(PartRow part, string folder)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            (settings with { RouteFolders = RouteFolders.Move(settings.RouteFolders, part.Key, folder, part.HomeFolder) })
                .Save(AppSettings.DefaultPath);

            if (folder.Length > 0)
                _open.Add(folder.Trim());

            Reload();

            Status.Text = folder.Length == 0
                ? $"«{part.Title}» — вне папки. Путь маршрута не менялся."
                : $"«{part.Title}» — в папке «{folder.Trim()}». Путь маршрута не менялся.";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось переложить: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Записывает свой домен из поля поиска — «напрямую».
    /// </summary>
    /// <remarks>
    /// <para>
    /// Звёздочка ставится сама: имя означает зону, и <c>example.com</c> должен
    /// покрывать поддомены — иначе человек напишет корень, а картинки с
    /// <c>cdn.example.com</c> пойдут мимо правила, и понять это по виду
    /// не выйдет.
    /// </para>
    /// <para>
    /// «Напрямую», а не выбранное заранее (владелец, 23.09). Режим, рецепт
    /// и пин правятся в строке, которая появится в списке, — там же, где
    /// у всех остальных частей; второй набор тех же выборов у поля был бы
    /// ещё одним местом, где они расходятся.
    /// </para>
    /// </remarks>
    private void AddOwn()
    {
        // Программа — единое правило процесса (ProgramRoutes).
        if (ProgramRoutes.Normalize(ProgramInput(Search.Text)) is { } program)
        {
            AddProgram(program);
            return;
        }

        var normalizedInput = DomainInput.SearchNeedle(Search.Text);

        if (AddressInput.Normalize(normalizedInput) is { } subnet)
        {
            AddSubnet(subnet);
            return;
        }

        if (DomainInput.Normalize(normalizedInput) is null)
        {
            Status.Text = "Это не похоже на имя сайта. Нужно что-то вроде example.com.";
            return;
        }

        // Ссылка в поиске сворачивается до созданного домена (внутри AddOwnDomain):
        // добавленный маршрут сразу остаётся на экране одной строкой без ручной правки поля.
        AddOwnDomain(normalizedInput);
    }

    /// <summary>
    /// Свой домен — правилом «*.имя», «напрямую» (UserRulesFile.AddOwnDomain),
    /// и сказать об этом.
    /// </summary>
    /// <returns><c>false</c> — не имя сайта или не записалось (сказано в строке).</returns>
    /// <remarks>
    /// Одно на поиск раздела и на «Сайт не открывается?» с «Главной». Одной
    /// строкой, без файла: файл заводится только по просьбе — ссылкой
    /// «список» в строке домена (владелец, 26.09). Пришло с «Главной» —
    /// показать заведённое, как показали бы найденное (<see cref="PendingReveal"/>).
    /// </remarks>
    private bool AddOwnDomain(string text, bool reveal = false)
    {
        try
        {
            if (UserRulesFile.AddOwnDomain(text, prepend: true) is not { } value)
            {
                Status.Text = "Это не похоже на имя сайта. Нужно что-то вроде example.com.";
                return false;
            }

            var name = value[2..];
            PlaceAdded("own|" + value);

            if (reveal)
                PendingReveal = name;
            else
            {
                EnsureDirectVisible();
                SetSearchSilently(name);
            }

            Reload();

            Status.Text = $"Записано: {name} → напрямую. Режим меняется в его строке ниже. "
                + "Применится при следующем запуске движков.";

            this.Offer($"Добавлен маршрут: {name}");
            return true;
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>Своя подсеть или адрес — правилом ip, сперва «напрямую», как свой домен.</summary>
    private void AddSubnet(string subnet)
    {
        try
        {
            var file = UserRulesFile.Load();
            file.Set(MatchKind.Ip, subnet, RoutingMode.Direct, recipe: null, prepend: true);
            file.Save();
            PlaceAdded(RouteKeys.Make(RouteKeys.Subnet, subnet));
            EnsureDirectVisible();
            SetSearchSilently(subnet);

            Reload();

            Status.Text = $"Записано: {subnet} → напрямую. Режим меняется в его строке ниже. "
                + "Применится при следующем запуске движков.";

            this.Offer($"Добавлен маршрут: {subnet}");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Спрашивает рецепт; <c>false</c> — человек передумал добавлять правило.
    /// </summary>
    /// <remarks>
    /// Отказ от окна — это отмена всего действия, а не молчаливое «решает
    /// пресет». Иначе закрытый крестиком выбор превращался бы в правило,
    /// которого не просили.
    /// </remarks>
    /// <param name="title">Что писать в заголовке окна.</param>
    /// <param name="domain">На чём проверять рецепты — настоящее имя.</param>
    /// <param name="own">
    /// Свой домен: «решает пресет» предлагается, только если пресет это имя
    /// знает. Иначе «десинк» без рецепта оставил бы его без обхода вовсе.
    /// </param>
    private bool AskRecipe(string title, string domain, bool own, out string? recipe, bool byAddress = false)
    {
        recipe = null;

        try
        {
            // Без выбранного пресета выбирать не из чего: рецепты берутся
            // из него. Правило при этом записывается как прежде.
            if (AppSettings.Load(AppSettings.DefaultPath).PresetName is not { } name
                || ZapretPaths.FindPreset(name) is not { } presetPath)
            {
                return true;
            }

            var preset = _preset is not null && string.Equals(_preset.FilePath, presetPath, StringComparison.OrdinalIgnoreCase)
                ? _preset
                : new PresetReader().Load(presetPath);

            var window = new RecipeWindow(title, domain, preset, presetOnlyIfKnown: own, byAddress: byAddress)
            {
                Owner = Window.GetWindow(this),
            };

            if (window.ShowDialog() != true)
                return false;

            recipe = string.IsNullOrEmpty(window.Chosen) ? null : window.Chosen;
            return true;
        }
        catch (Exception)
        {
            // Пресет не прочитался — выбирать не из чего, но и мешать записи
            // правила незачем: без рецепта оно ведёт себя как прежде.
            return true;
        }
    }

    /// <summary>
    /// Убирает своё доменное правило.
    /// </summary>
    /// <remarks>
    /// Кнопка переехала из карточки «Свой домен» в строку общего списка,
    /// поэтому в <c>Tag</c> теперь ключ строки, а не голое имя. Разбирается
    /// он тем же способом, что у пина и выбора маршрута: один вид ключа
    /// на все действия над строкой.
    /// </remarks>
    private void RemoveOwn(string key)
    {
        if (RouteKeys.Parse(key) is not var (kind, value)
            || kind is not (RouteKeys.Own or RouteKeys.Program or RouteKeys.Subnet))
        {
            return;
        }

        try
        {
            if (kind == RouteKeys.Program)
            {
                ProgramRoutes.RemoveProcess(value, AppSettings.DefaultPath, UserRulesFile.DefaultPath);
            }
            else
            {
                var file = UserRulesFile.Load();
                // И правило, и файл: свой список без правила — мусор, который
                // никто не читает и никто не увидит.
                file.Remove(RouteKeys.MatchOf(kind, value), value);
                file.Save();

                if (kind == RouteKeys.Own)
                    OwnLists.Delete(value);
            }

            // Перечитываем целиком: строка ушла из общего списка,
            // а не только из карточки.
            Reload();
            var name = OwnLists.IsOwn(value) ? OwnLists.NameOf(value) : value.TrimStart('*', '.');

            Status.Text = kind == RouteKeys.Own
                ? $"Убрано: {name} вместе с его списком. Применится при следующем запуске движков."
                : $"Убрано: {name}. Применится при следующем запуске движков.";
            this.Offer($"Убран маршрут: {name}");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось убрать: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Записывает выбранный маршрут.
    /// </summary>
    /// <remarks>
    /// Применяется перезапуском, и об этом сказано прямо. Сами не
    /// перезапускаем: движки несут весь трафик машины, и ронять их в ответ
    /// на выбор в списке — не та цена, на которую человек соглашался.
    /// </remarks>
    /// <summary>
    /// Кнопка пути в строке: окно пути (<see cref="PathWindow"/>) — с 19.10 вместо меню.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Кнопкой, а не списком выбора (13.10): карточки «Маршрутов» стоят
    /// в две колонки без виртуализации (MasonryPanel), а список выбора —
    /// самый тяжёлый элемент строки, и сотня их разом тормозила раздел ещё
    /// до виртуализации.
    /// </para>
    /// <para>
    /// С 19.10 — окном (владелец, идеи №6): меню из четырёх путей не вмещало
    /// пулов серверов. «Рецепт…» — кнопкой у десинка: прежде, чтобы сменить
    /// рецепт, выбирали «десинк» при уже выбранном «десинке».
    /// </para>
    /// </remarks>
    private void OnRouteMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PartRow row } || !row.CanRoute)
            return;

        // Окно пути (владелец 19.10, идеи №6) — следующим ходом, как и окно
        // рецепта: из обработчика нажатия модальное окно открывать не стоит.
        Dispatcher.BeginInvoke(() => AskPath(row), DispatcherPriority.Background);
    }

    private bool _askingPath;

    /// <summary>
    /// Окно пути: по умолчанию, напрямую, десинк с рецептом, через VPN с пулом, выключено.
    /// </summary>
    private async void AskPath(PartRow row)
    {
        if (_askingPath)
            return;

        _askingPath = true;

        try
        {
            var parsed = RouteKeys.Parse(row.Key);
            bool isProgram = parsed is (RouteKeys.Program, _);
            bool isIpSet = parsed is (RouteKeys.IpSet, _);
            bool canRecipe = parsed is (var kind, _) && RouteKeys.TakesRecipe(kind)
                && (isProgram || isIpSet || row.Probe is { Length: > 0 });

            var current = !row.Explicit && row.DefaultLabel is not null
                ? PathPick.Default
                : row.Special switch
                {
                    RouteSpecial.ServicePin => PathPick.ServicePin,
                    RouteSpecial.RelayPin => PathPick.RelayPin,
                    RouteSpecial.TgProxy => PathPick.TgProxy,
                    _ => row.Applied switch
                    {
                        0 => PathPick.Direct,
                        1 => PathPick.Desync,
                        PartRow.Off => PathPick.Off,
                        _ => PathPick.Proxy,
                    },
                };

            var specials = await SpecialsOf(row);

            if (!IsLoaded || !IsVisible)
                return;

            PathProgramOptions? programOptions = null;
            AppSettings? currentSettings = null;
            if (isProgram && parsed is (_, var programName))
            {
                currentSettings = AppSettings.Load(AppSettings.DefaultPath);
                programOptions = new PathProgramOptions
                {
                    Program = programName,
                    HybridMode = currentSettings.Mode == OperatingMode.Selective,
                    CaptureSitesOnly = currentSettings.NeedsDesync && currentSettings.Capture == CaptureWidth.Sites,
                    AutoFill = ProgramRoutes.IsAutoFillEnabled(currentSettings, programName),
                    DomainCount = ProgramRoutes.Entries(ProgramRoutes.DomainsPath(programName)).Count,
                    AddressCount = ProgramRoutes.Entries(ProgramRoutes.AddressesPath(programName)).Count,
                    UdpRecipe = row.UdpRecipe,
                    OnAutoFillChanged = on =>
                    {
                        try
                        {
                            ProgramRoutes.SetAutoFill(programName, on, AppSettings.DefaultPath);
                            Reload();
                        }
                        catch (Exception ex)
                        {
                            Status.Text = "Не удалось изменить автопополнение: " + ex.GetBaseException().Message;
                        }
                    },
                    OnOpenDomains = () => OpenProgramListFile(programName, domains: true),
                    OnOpenAddresses = () => OpenProgramListFile(programName, domains: false),
                };
            }

            var desyncNote = isProgram || isIpSet
                ? row.Applied == 1 && !string.IsNullOrWhiteSpace(row.Recipe)
                    ? FormatProgramTcpNote(RecipeLabel(row.Recipe).Mode)
                    : "TCP: по секциям пресета"
                : row.Applied == 1
                    ? row.Mode
                    : canRecipe
                        ? "Чинит пресет; свой рецепт — кнопкой «Рецепт…», когда десинк выбран."
                        : "Чинят секции пресета по адресам — своего рецепта у одиночных подсетей нет.";

            var existingDns = parsed is var (peekKind, peekValue)
                ? UserRulesFile.Load().Entries
                    .FirstOrDefault(e => e.Match == RouteKeys.MatchOf(peekKind, peekValue) && e.Matches(peekValue))?.Dns
                : null;
            var dnsSettings = currentSettings ?? AppSettings.Load(AppSettings.DefaultPath);
            PathIpSetOptions? ipSetOptions = isIpSet
                ? new PathIpSetOptions
                {
                    CaptureSitesOnly = dnsSettings.NeedsDesync && dnsSettings.Capture == CaptureWidth.Sites,
                    UdpRecipe = row.UdpRecipe,
                    DesyncWarning = IpSetDesyncWarning(parsed?.Value, dnsSettings),
                }
                : null;
            var defaultRouteMode = row.Applied switch
            {
                1 => RoutingMode.Desync,
                2 => RoutingMode.Proxy,
                _ => RoutingMode.Direct,
            };

            var window = new PathWindow(row.Title, current, row.PoolId, row.DefaultLabel, canRecipe, desyncNote, _pools,
                probe: row.Probe is { Length: > 0 } probe ? probe : null, specials: specials, program: programOptions,
                dns: existingDns, dnsSettings: dnsSettings, defaultRouteMode: defaultRouteMode, ipSet: ipSetOptions)
            {
                Owner = Window.GetWindow(this),
            };

            if (window.ShowDialog() != true || parsed is not var (routeKind, value))
            {
                if (window.ResourcesChanged)
                {
                    Reload();
                    if (window.ResourcesNeedRestart)
                        this.Offer("Маршруты сторонних ресурсов изменены");
                }

                return;
            }

            var match = RouteKeys.MatchOf(routeKind, value);

            // Особый путь — своя запись: hosts, пометка в файле, прокси Telegram.
            if (window.Picked is PathPick.ServicePin or PathPick.RelayPin or PathPick.TgProxy)
            {
                await WriteSpecialAsync(row, value, match, window, specials);
                return;
            }

            // Ушли с особого пути — его пины снимаются, пометка тоже.
            bool left = row.Special != RouteSpecial.None && LeaveSpecial(row, value, match);

            // В sing-box DNS маршрутизируется по доменам, не по имени процесса (MatchKind.Process)
            // и не по спискам IP (MatchKind.IpSet), поэтому точечный dns: для них не записывается.
            var selectedDns = isProgram || isIpSet ? null : window.SelectedDns;
            bool dnsChanged = !(isProgram || isIpSet)
                && !string.Equals(DnsProfiles.NormalizeId(existingDns), DnsProfiles.NormalizeId(selectedDns), StringComparison.OrdinalIgnoreCase);

            switch (window.Picked)
            {
                case PathPick.Default:
                    if (dnsChanged && selectedDns is not null)
                    {
                        var mode = row.Applied switch
                        {
                            1 => RoutingMode.Desync,
                            2 => RoutingMode.Proxy,
                            _ => RoutingMode.Direct,
                        };
                        Write(row.Key, value, match, mode, recipe: null, dns: selectedDns);
                    }
                    else if (row.Explicit)
                    {
                        ResetRoute(row);
                    }
                    break;

                case PathPick.Direct:
                    if (dnsChanged)
                        Write(row.Key, value, match, RoutingMode.Direct, recipe: null, dns: selectedDns);
                    else
                        Choose(row, 0, selectedDns, dnsChanged);
                    break;

                case PathPick.Off:
                    Choose(row, PartRow.Off);
                    break;

                case PathPick.Desync when window.RecipeWanted && (isProgram || isIpSet || row.Probe is { Length: > 0 }):
                    AskLater(row.Key, value, (isProgram || isIpSet) ? string.Empty : row.Probe!, match, RoutingMode.Desync,
                        udpRecipe: (isProgram || isIpSet) ? window.UdpRecipe : null,
                        dns: selectedDns);
                    break;

                // Рецепт (или десинк пресета при FoundRecipe == null) нашёл автоподбор окна.
                case PathPick.Desync when window.HasFoundRecipe:
                    Write(row.Key, value, match, RoutingMode.Desync, recipe: window.FoundRecipe, dns: selectedDns);
                    break;

                case PathPick.Desync when isProgram || isIpSet:
                    if (row.Applied != 1
                        || !row.Explicit
                        || !string.Equals(row.UdpRecipe ?? string.Empty, window.UdpRecipe ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    {
                        Write(row.Key, value, match, RoutingMode.Desync,
                            recipe: row.Applied == 1 ? row.Recipe : null,
                            udpRecipe: window.UdpRecipe);
                    }
                    break;

                case PathPick.Desync:
                    if (dnsChanged && row.Explicit && row.Applied == 1)
                    {
                        var existingRecipe = UserRulesFile.Load().Entries
                            .FirstOrDefault(e => e.Match == match && e.Matches(value))?.Recipe;
                        Write(row.Key, value, match, RoutingMode.Desync, recipe: existingRecipe, dns: selectedDns);
                    }
                    else
                    {
                        Choose(row, 1, selectedDns, dnsChanged);
                    }
                    break;

                case PathPick.Proxy:
                    // Для программы «Через VPN» в «Гибриде» сразу готовим файлы списков
                    // для выборочного захвата ETW, не трогая выбор автопополнения, если он уже задан.
                    if (isProgram)
                    {
                        ProgramRoutes.EnsureLists(value);
                        var latest = currentSettings ?? AppSettings.Load(AppSettings.DefaultPath);
                        if (!latest.ProgramRoutes.Any(p => string.Equals(p.Program, value, StringComparison.OrdinalIgnoreCase)))
                            ProgramRoutes.SetAutoFill(value, on: true, AppSettings.DefaultPath);
                    }

                    // Тот же путь в тот же пул и тем же DNS — не выбор: правило не переписываем.
                    if (row.Explicit && row.Applied == 2 && row.PoolId == window.Pool && !dnsChanged)
                        break;

                    Write(row.Key, value, match, RoutingMode.Proxy, recipe: null,
                        server: window.Pool is { } pool ? ServerPools.RuleServer(pool) : null,
                        dns: selectedDns);
                    break;
            }

            // Тот же режим без особого пути (пин посредника → «напрямую») Choose не
            // переписывает — запись уже сменена снятием, перечитать раздел надо здесь.
            if (left || window.ResourcesChanged)
            {
                Reload();

                if (left || window.ResourcesNeedRestart)
                    this.Offer(left ? "Маршрут изменён" : "Маршруты сторонних ресурсов изменены");
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не удалось открыть выбор пути: " + ex.GetBaseException().Message;
        }
        finally
        {
            _askingPath = false;
        }
    }

    /// <summary>Какие особые пути есть у строки — для окна пути.</summary>
    private async Task<PathSpecials> SpecialsOf(PartRow row)
    {
        if (RouteKeys.Parse(row.Key) is not var (kind, value))
            return new PathSpecials();

        bool own = kind == RouteKeys.Own;
        var root = _zapretRoot;

        var solution = own ? null : await Task.Run(() => NetZapret.Supervisor.RouteSpecialPaths.SolutionFor(value, root));
        string? blocked = null;

        if (solution is not null)
            blocked = PinSolutions.Unavailable(solution, await HostsEditor.HasIpV6Async(CancellationToken.None));

        Func<PinWindow>? picker = null;

        if (row.CanPin)
        {
            if (own)
            {
                var zones = RouteKeys.Zones(row.Key, root);
                picker = () => new PinWindow(value, zones);
            }
            else if (ServiceCatalog.All.FirstOrDefault(s => s.Parts.Any(p => string.Equals(p.List, value, StringComparison.OrdinalIgnoreCase)))
                is { } service
                && service.Parts.First(p => string.Equals(p.List, value, StringComparison.OrdinalIgnoreCase)) is { } part)
            {
                picker = () => new PinWindow(service, part);
            }
        }

        return new PathSpecials
        {
            Solution = solution,
            SolutionBlocked = blocked,
            RelayPicker = picker,
            TgProxy = !own && NetZapret.Supervisor.RouteSpecialPaths.IsTelegramApp(value) && NetZapret.Supervisor.RouteSpecialPaths.TgProxyShipped(),
            Current = row.Special,
            CurrentPin = row.SpecialPin,
            CurrentNames = row.SpecialNames,
            List = own && !OwnLists.IsOwn(value) ? null : value,
        };
    }

    /// <summary>
    /// Записывает особый путь: сперва hosts (не встал — в файле ничего не меняется), затем правило.
    /// </summary>
    private async Task WriteSpecialAsync(PartRow row, string value, MatchKind match, PathWindow window, PathSpecials specials)
    {
        try
        {
            var file = UserRulesFile.Load();
            var old = file.Entries.FirstOrDefault(e => e.Match == match && e.Matches(value));

            var special = window.Picked switch
            {
                PathPick.ServicePin => RouteSpecial.ServicePin,
                PathPick.RelayPin => RouteSpecial.RelayPin,
                _ => RouteSpecial.TgProxy,
            };

            // Пин посредника, выбранный раньше, остаётся, если адрес заново не подбирали.
            if (special == RouteSpecial.RelayPin && window.RelayChosen is null && old?.Special == RouteSpecial.RelayPin)
                return;

            var pin = special switch
            {
                RouteSpecial.ServicePin => specials.Solution?.Id,
                RouteSpecial.RelayPin => window.RelayChosen?.Source,
                _ => null,
            };

            var hosts = special == RouteSpecial.RelayPin && window.RelayChosen is { } chosen
                ? chosen.Hosts.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)[p.Value], StringComparer.OrdinalIgnoreCase)
                : null;

            // Рецепт десинка: если автоподбор явно подобрал десинк для пина сервиса — пишем его
            // (включая null для десинка пресета), иначе сохраняем прежний не-pass рецепт маршрута.
            var recipe = RouteSpecials.ModeOf(special) == RoutingMode.Desync
                ? (window.HasFoundRecipe
                    ? window.FoundRecipe
                    : old is { Off: false, Mode: RoutingMode.Desync }
                        && !string.Equals(old.Recipe?.Trim(), RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase)
                        ? old.Recipe
                        : null)
                : null;

            var entry = new UserRuleEntry
            {
                Match = match,
                Value = value,
                Mode = RouteSpecials.ModeOf(special),
                Recipe = recipe,
                Special = special,
                Pin = pin,
                PinHosts = hosts ?? UserRuleEntry.NoHosts,
            };

            // IPv6 проверяем до снятия прежнего пина: если проверка упадёт, старый пин останется цел.
            bool hasIpV6 = special is RouteSpecial.ServicePin or RouteSpecial.RelayPin
                && await HostsEditor.HasIpV6Async(CancellationToken.None);

            // Прежний пин другого рода или другого посредника — прочь.
            if (old is { Special: RouteSpecial.ServicePin or RouteSpecial.RelayPin }
                && (old.Special != special || !string.Equals(old.Pin, pin, StringComparison.OrdinalIgnoreCase) || hosts is not null))
            {
                RoutePins.Remove(old);
            }

            string note = string.Empty;
            int pinnedCount = 0;

            if (special is RouteSpecial.ServicePin or RouteSpecial.RelayPin)
            {
                var result = RoutePins.Apply(entry, hasIpV6);

                if (result?.Reverted is { } reverted)
                {
                    if (IsLoaded)
                        Status.Text = "hosts откатили сразу после записи — " + reverted + ". Маршрут не тронут.";
                    return;
                }

                _ = HostsEditor.FlushDnsAsync();
                pinnedCount = result?.Pinned ?? 0;
                note = result is null ? " Пинов не поставлено — в записи нет адресов." : $" В hosts имён: {result.Pinned} в нашем блоке.";
            }

            if (special == RouteSpecial.TgProxy)
            {
                TgWsProxy.Switch(AppSettings.Load(AppSettings.DefaultPath), on: true).Save(AppSettings.DefaultPath);
                EngineControl.SyncTelegramProxy();
                note = " Прокси Telegram включён; добавьте его в Telegram ссылкой с вкладки «TG Proxy», если ещё не добавлен.";
            }

            var within = ServiceCatalog.All.SelectMany(s => s.Parts)
                .FirstOrDefault(p => string.Equals(p.List, value, StringComparison.OrdinalIgnoreCase))?.Within;

            file = UserRulesFile.Load();
            file.SetSpecial(match, value, special, recipe, pin, hosts ?? (special == RouteSpecial.RelayPin ? old?.PinHosts : null), before: within);
            file.Save();

            Journal.Write("маршруты", $"«{row.Title}»: поставлен {RouteSpecials.Describe(special, pin)}"
                + (pinnedCount > 0 ? $", в hosts имён {pinnedCount}" : string.Empty));

            if (!IsLoaded)
                return;

            Reload();

            Status.Text = $"Записано: «{row.Title}» → {RouteSpecials.Describe(special, pin)}.{note} Применится при следующем запуске движков.";
            this.Offer("Маршрут изменён");
            OfferDiscordRestartIfNeeded(value);
        }
        catch (UnauthorizedAccessException)
        {
            if (IsLoaded)
                Status.Text = "hosts не записался: нужны права администратора. Маршрут не тронут.";
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Уход с особого пути: пины записи снимаются из hosts, пометка — из файла.
    /// </summary>
    /// <returns>Запись изменилась.</returns>
    /// <remarks>
    /// Снимаются только имена на записанных адресах (<see cref="RoutePins.Remove"/>):
    /// имя, перебитое человеком своим адресом, — уже его выбор.
    /// </remarks>
    private bool LeaveSpecial(PartRow row, string value, MatchKind match)
    {
        try
        {
            var file = UserRulesFile.Load();
            int index = file.Entries.ToList().FindIndex(e => e.Match == match && e.Matches(value));

            if (index < 0 || file.Entries[index].Special == RouteSpecial.None)
                return false;

            var old = file.Entries[index];
            var removed = RoutePins.Remove(old);

            if (removed.Count > 0)
                _ = HostsEditor.FlushDnsAsync();

            file.ReplaceAt(index, old with { Special = RouteSpecial.None, Pin = null, PinHosts = UserRuleEntry.NoHosts });
            file.Save();

            Journal.Write("маршруты", $"«{row.Title}»: снят {RouteSpecials.Describe(old.Special, old.Pin)}"
                + (removed.Count > 0 ? $", из hosts убрано имён {removed.Count}" : string.Empty));

            return true;
        }
        catch (UnauthorizedAccessException)
        {
            Status.Text = "Пин из hosts не снят: нужны права администратора.";
            return false;
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось снять особый путь: " + ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>
    /// Снимает своё правило маршрута — он идёт, как задано базовыми правилами.
    /// </summary>
    private void ResetRoute(PartRow row)
    {
        if (RouteKeys.Parse(row.Key) is not var (kind, value))
            return;

        try
        {
            var file = UserRulesFile.Load();

            if (file.Remove(RouteKeys.MatchOf(kind, value), value))
                file.Save();

            Reload();

            Status.Text = $"«{row.Title}» — по умолчанию: {row.DefaultLabel}. Применится при следующем запуске движков.";
            this.Offer("Маршрут изменён");
            OfferDiscordRestartIfNeeded(value);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Записывает выбранный путь строки.</summary>
    /// <remarks>
    /// Применяется перезапуском, и об этом сказано прямо. Сами не
    /// перезапускаем: движки несут весь трафик машины, и ронять их в ответ
    /// на выбор в списке — не та цена, на которую человек соглашался.
    /// </remarks>
    private void Choose(PartRow current, int choice, string? dns = null, bool dnsChanged = false)
    {
        // Выбор того же самого — не выбор: правило не переписываем.
        if (choice == current.Applied && !dnsChanged)
            return;

        var key = current.Key;
        var parts = key.Split('|', 2);

        if (parts.Length != 2)
            return;

        var match = RouteKeys.MatchOf(parts[0], parts[1]);

        if (choice == PartRow.Off)
        {
            WriteOff(key, match);
            return;
        }

        var mode = choice switch
        {
            0 => RoutingMode.Direct,
            1 => RoutingMode.Desync,
            _ => RoutingMode.Proxy,
        };

        // Рецепт спрашиваем и у сервисов, а не только у своих доменов.
        // Именно здесь он и нужен чаще: сервис — это список из десятков имён,
        // и когда пресет их не открывает, руками разбираться не в чем.
        //
        // У списков адресов не спрашиваем: рецепт применяется по имени
        // в приветствии TLS, а в правиле по адресу имени нет вовсе.
        // Проверять надо на настоящем имени из списка, а не на названии
        // сервиса: «discord» не разрешается, и на нём любой рецепт отвечает
        // «не помогает».
        var example = current.Probe;

        if (mode == RoutingMode.Desync && match is MatchKind.HostList or MatchKind.Domain
            && !string.IsNullOrWhiteSpace(example))
        {
            // Окно выбора поднимается не отсюда, а следующим ходом очереди
            // сообщений. Внутри обработчика выбора нельзя: список ещё
            // не закончил свою работу и успевает поднять событие второй раз,
            // а мы на нём открываем второе модальное окно. Тогда первое
            // остаётся на экране, но нажать в нём ничего нельзя — поверх
            // стоит модальное, и «выбрать» не отзывается вовсе.
            AskLater(key, parts[1], example, match, mode, dns: dns);
            return;
        }

        Write(key, parts[1], match, mode, recipe: null, dns: dns);
    }

    /// <summary>Не спрашиваем ли рецепт прямо сейчас.</summary>
    /// <remarks>
    /// Страховка на случай, если событие выбора придёт ещё раз, пока окно
    /// открыто: второе окно поверх первого делает первое недоступным.
    /// </remarks>
    private bool _asking;

    private void AskLater(
        string key,
        string list,
        string example,
        MatchKind match,
        RoutingMode mode,
        string? udpRecipe = null,
        string? dns = null)
    {
        if (_asking)
            return;

        _asking = true;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                var title = match == MatchKind.Process ? list : ServiceName(list);
                if (!AskRecipe(title, example, key.StartsWith(RouteKeys.Own + "|", StringComparison.Ordinal), out var recipe, byAddress: match == MatchKind.IpSet))
                {
                    // Отказ от выбора — отказ от всего действия. Список при
                    // этом остался на новом значении, и его надо вернуть.
                    Reload();
                    return;
                }

                Write(key, list, match, mode, recipe, udpRecipe: udpRecipe, dns: dns);
            }
            finally
            {
                _asking = false;
            }
        }), DispatcherPriority.Background);
    }

    private void Write(string key, string list, MatchKind match, RoutingMode mode, string? recipe, string? server = null, string? udpRecipe = null, string? dns = null)
    {
        var parts = key.Split('|', 2);

        try
        {
            var file = UserRulesFile.Load();

            // Часть внутри более широкого списка — раньше его правила (ServicePart.Within).
            var within = ServiceCatalog.All.SelectMany(s => s.Parts)
                .FirstOrDefault(p => string.Equals(p.List, parts[1], StringComparison.OrdinalIgnoreCase))?.Within;

            file.Set(match, parts[1], mode, recipe, before: within, server: server, udpRecipe: udpRecipe, dns: dns, clearDns: dns is null);
            file.Save();

            // Перечитываем сразу: подпись слева и сводка папки считаются при
            // сборке строк, и без этого они показывали прежний маршрут до тех
            // пор, пока человек не уйдёт с вкладки и не вернётся. Раскрытые
            // папки перерисовку переживают, так что список остаётся на месте.
            Reload();

            var pool = ServerPools.Find(_pools ?? [], ServerPools.IdOf(server));
            var udpTitle = UdpRecipeCatalog.Find(udpRecipe)?.ShortTitle ?? udpRecipe;
            var dnsNote = !string.IsNullOrWhiteSpace(dns)
                ? $" · DNS: {DnsProfiles.DescribeRuleDns(dns, _dnsProfiles, DnsPath.ProviderName, compact: true)}"
                : string.Empty;

            Status.Text = pool is not null
                ? $"Записано: {parts[1]} → через VPN, пул «{pool.Name}»{dnsNote}. Применится при следующем запуске движков."
                : !string.IsNullOrEmpty(recipe) && !string.IsNullOrEmpty(udpTitle)
                ? $"Записано: {parts[1]} → десинк (TCP: «{recipe}», UDP: «{udpTitle}»){dnsNote}. Применится при следующем запуске движков."
                : !string.IsNullOrEmpty(udpTitle)
                ? $"Записано: {parts[1]} → десинк ({udpTitle}){dnsNote}. Применится при следующем запуске движков."
                : string.IsNullOrEmpty(recipe)
                ? $"Записано: {parts[1]} → {Describe(mode)}{dnsNote}. Применится при следующем запуске движков."
                : $"Записано: {parts[1]} → десинк рецептом «{recipe}»{dnsNote}. "
                  + "Применится при следующем запуске движков.";

            // VPN выбран, а имена прибиты — пин перебьёт маршрут (PinConflict).
            if (mode == RoutingMode.Proxy
                && PinConflict.Offer(Window.GetWindow(this), ZonesOf(match, parts[1])) is { } pinNote)
            {
                Status.Text += "  " + pinNote;
            }

            this.Offer("Маршрут изменён");
            OfferDiscordRestartIfNeeded(parts[1]);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Выключает часть: не действует ни своё правило, ни заводское (<see cref="RoutingRule.Off"/>).
    /// </summary>
    /// <remarks>
    /// Запись ставится туда же, куда и выбор режима, — раньше более широкого
    /// списка (<c>ServicePart.Within</c>): место в файле у неё ничего не решает,
    /// но и прыгать по файлу при переключении туда-обратно незачем.
    /// </remarks>
    private void WriteOff(string key, MatchKind match)
    {
        var parts = key.Split('|', 2);

        try
        {
            var file = UserRulesFile.Load();

            var within = ServiceCatalog.All.SelectMany(s => s.Parts)
                .FirstOrDefault(p => string.Equals(p.List, parts[1], StringComparison.OrdinalIgnoreCase))?.Within;

            file.SetOff(match, parts[1], before: within);
            file.Save();
            Reload();

            Status.Text = $"Выключено: {parts[1]}. Его имена теперь решают другие правила, "
                + "а нет таких — умолчание режима. Применится при следующем запуске движков.";

            this.Offer("Маршрут изменён");
            OfferDiscordRestartIfNeeded(parts[1]);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    private bool _offeringDiscordRestart;

    /// <summary>
    /// Если включено «Предлагать перезапуск Discord» в «Настройках маршрутов»,
    /// маршрут относится к Discord и клиент запущен — спрашивает и перезапускает его.
    /// </summary>
    private void OfferDiscordRestartIfNeeded(string target)
    {
        if (_offeringDiscordRestart || !NetZapret.Supervisor.DiscordRestart.IsDiscordRoute(target))
            return;

        AppSettings settings;
        try
        {
            settings = AppSettings.Load(AppSettings.DefaultPath);
        }
        catch (Exception)
        {
            return;
        }

        if (!settings.OfferDiscordRestart)
            return;

        _offeringDiscordRestart = true;

        _ = Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                bool running = await Task.Run(NetZapret.Supervisor.DiscordRestart.IsRunning);
                if (!running || !IsLoaded || !IsVisible)
                    return;

                var note = EngineControl.IsRunning
                    ? "Discord запоминает голосовые серверы на весь сеанс и заметит новый маршрут после перезапуска движков и самого Discord.\n\nПерезапустить Discord сейчас?"
                    : "Discord запоминает голосовые серверы на весь сеанс и заметит новый маршрут только после перезапуска.\n\nПерезапустить Discord сейчас?";

                if (!ConfirmDialog.Ask(
                        this,
                        "Перезапуск Discord",
                        note,
                        "Перезапустить",
                        "Позже",
                        ConfirmTone.Neutral))
                    return;

                if (IsLoaded)
                    Status.Text = "Перезапускаю Discord…";

                var outcome = await NetZapret.Supervisor.DiscordRestart.RestartAsync();
                Journal.Write("Discord", outcome.Message);

                if (IsLoaded)
                    Status.Text = outcome.Message;
            }
            catch (Exception ex)
            {
                if (IsLoaded)
                    Status.Text = "Не удалось перезапустить Discord: " + ex.GetBaseException().Message;
            }
            finally
            {
                _offeringDiscordRestart = false;
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>Имена, которые покрывает правило: список раскрывается, домен — как есть.</summary>
    /// <remarks>У правил по адресам имён нет — и пинов под ними быть не может.</remarks>
    private IReadOnlyList<string> ZonesOf(MatchKind match, string value) => match switch
    {
        MatchKind.HostList => HostListReader.Read(value, _zapretRoot, out _),
        MatchKind.Domain => [value],
        _ => [],
    };

    /// <summary>
    /// Рецепт, выбранный для этого списка; <c>null</c> — решает пресет.
    /// </summary>
    /// <remarks>
    /// Читается из пользовательских правил при каждой сборке строк, а не
    /// хранится рядом: правило могли поправить в файле руками, и вторая копия
    /// разошлась бы с ним молча.
    /// </remarks>
    private string? RecipeFor(string listPath, bool byAddress = false) =>
        _own.Entries.FirstOrDefault(e =>
            e.Match == (byAddress ? MatchKind.IpSet : MatchKind.HostList)
            && !e.Off
            && e.Mode == RoutingMode.Desync
            && e.Matches(listPath))?.Recipe;

    private string? UdpRecipeFor(string listPath) =>
        _own.Entries.FirstOrDefault(e =>
            e.Match == MatchKind.IpSet
            && !e.Off
            && e.Mode == RoutingMode.Desync
            && e.Matches(listPath))?.UdpRecipe;

    /// <summary>
    /// Чем именно пойдёт эта часть.
    /// </summary>
    /// <remarks>
    /// <para>
    /// «Десинк» сам по себе не говорит ничего: он означает «мимо туннеля,
    /// решает пресет», а решить пресет может и «не трогать», и «ничего
    /// не знаю об этом имени». И то и другое выглядело в списке одинаково
    /// с работающим правилом — а это ровно тот случай, из-за которого
    /// разбираться приходилось замерами.
    /// </para>
    /// <para>
    /// Показывается название приёма, а не имя секции, у которой он взят.
    /// Секции пресета названы по тому, что чинят, и подпись выходила вроде
    /// «десинк: rutracker.org» у Speedtest — человек читал это как ошибку.
    /// </para>
    /// <para>
    /// Первая совпавшая секция и решает: winws2 отдаёт пакет первому профилю,
    /// чей фильтр совпал, и дальше не смотрит.
    /// </para>
    /// </remarks>
    /// <summary>Приёмы набора без настроек — то же, что показывает каталог.</summary>
    private static string Technique(IReadOnlyList<string> steps) =>
        string.Join(" + ", steps
            .Select(s => s.IndexOf(':') is var at && at > 0 ? s[..at] : s)
            .Distinct(StringComparer.Ordinal));

    /// <summary>
    /// Приёмы, которые умеет движок; пусто, если прочитать не вышло.
    /// </summary>
    /// <remarks>
    /// Читается раз на перезагрузку раздела, а не на каждую из восьмидесяти
    /// частей: модули лежат в пятнадцати файлах, и перечитывать их столько
    /// раз значило бы открывать раздел секундами — на этом уже обжигались
    /// со списками пресета.
    /// </remarks>
    private IReadOnlyDictionary<string, string>? _providers;

    /// <summary>
    /// Выбранный рецепт: подпись пути приёмами и подсказка с его именем и шагами.
    /// </summary>
    /// <remarks>
    /// Одно место на маршруты каталога, свои домены и маршруты программ: у своих
    /// строк подпись пути прежде была просто «десинк», а имя рецепта — в первой
    /// подписи, где обрезалось.
    /// </remarks>
    private (string Mode, string? Tip) RecipeLabel(string stored)
    {
        var tip = $"Рецепт «{stored}»";

        if (_preset is null)
            return ($"десинк: {stored} — пресет не выбран", tip);

        // По обоим источникам. Пока спрашивали один пресет, рецепт,
        // выбранный из каталога, объявлялся отсутствующим — сразу
        // после того, как человек его выбрал.
        var found = RecipeResolver.Find(_preset, stored, _providers);

        if (!found.Found)
            return ($"десинк: {stored} — не найден ни в пресете, ни в каталоге", tip);

        // Нехватка модуля названа отдельно и не сглажена: с таким
        // рецептом winws2 не поднимется вовсе, и без десинка останется
        // не одно это имя, а все.
        if (found.MissingModules.Count > 0)
            return ($"десинк: {stored} — нужен модуль " + string.Join(", ", found.MissingModules), tip);

        return ("десинк: " + Technique(found.Steps), tip + ":\n" + string.Join("\n", found.Steps));
    }

    private static string FormatProgramTcpNote(string recipeMode) =>
        recipeMode.StartsWith("десинк: ", StringComparison.OrdinalIgnoreCase)
            ? "TCP: " + recipeMode["десинк: ".Length..]
            : "TCP: " + recipeMode;

    /// <summary>Свой рецепт части каталога, если он действует; иначе <c>null</c>.</summary>
    private string? ChosenRecipe(ServiceRouting.PartStatus part) =>
        !part.Off && part.Mode == RoutingMode.Desync && RecipeFor(part.Part.List, part.Part.ByAddress) is { } stored && !string.IsNullOrWhiteSpace(stored)
            ? stored
            : null;

    /// <summary>Свой UDP-/игровой рецепт адресной части каталога, если он действует; иначе <c>null</c>.</summary>
    private string? ChosenUdpRecipe(ServiceRouting.PartStatus part) =>
        part.Part.ByAddress && !part.Off && part.Mode == RoutingMode.Desync && UdpRecipeFor(part.Part.List) is { } stored && !string.IsNullOrWhiteSpace(stored)
            ? stored
            : null;

    private string Describe(ServiceRouting.PartStatus part)
    {
        // Режим выключенной части — чужой: тот, куда её имена уводит
        // следующее совпавшее правило или умолчание. Его и называем, иначе
        // «выключено» читалось бы как «никуда».
        if (part.Off)
            return $"выключено — решают другие правила: {Describe(part.Mode)}";

        if (part.Mode != RoutingMode.Desync)
            return part.DescribeMode();

        var storedTcp = RecipeFor(part.Part.List, part.Part.ByAddress);
        var storedUdp = part.Part.ByAddress ? UdpRecipeFor(part.Part.List) : null;
        bool hasTcp = !string.IsNullOrWhiteSpace(storedTcp);
        bool hasUdp = !string.IsNullOrWhiteSpace(storedUdp);

        if (hasTcp && hasUdp)
        {
            var udpShort = UdpRecipeCatalog.Find(storedUdp)?.ShortTitle ?? storedUdp!.Trim();
            return $"{RecipeLabel(storedTcp!).Mode} · {udpShort}";
        }

        // Свой выбор важнее пресетовского: он и стоит первым в командной
        // строке. Хранится имя секции, показывается название приёма.
        if (hasTcp)
            return RecipeLabel(storedTcp!).Mode;

        if (hasUdp)
        {
            var udpShort = UdpRecipeCatalog.Find(storedUdp)?.ShortTitle ?? storedUdp!.Trim();
            return $"десинк: {udpShort}";
        }

        if (_preset is null)
            return "десинк: пресет не выбран";

        if (part.Part.ByAddress)
            return "десинк";

        // Через готовый указатель, а не перечитывая списки пресета заново.
        // Прежде этот вопрос задавался на каждую из восьмидесяти частей,
        // и каждый раз читался весь пресет: в russia-blacklist.txt сто
        // семнадцать тысяч имён, и он оказывался прочитан восемьдесят раз.
        // Раздел от этого открывался секундами.
        var section = part.Part.Bulk ? _zones?.ForList(part.Part.List) : _zones?.FirstFor(part.Domains);

        // Здесь 23.09 стояло «по факту напрямую: пресет не чинит / пропускает»,
        // серым, как «напрямую». Это была моя ошибка, и дорогая. Смотрелись
        // только секции пресета по именам, а секции по адресам (ipset)
        // и по классификатору продолжают работать с трафиком такой части
        // по IP. По этой подписи 30 частей перевели на «напрямую» — а он
        // со щитом выключает и эти секции. EA перестал подключаться
        // к серверам, Riot вёл себя через раз (владелец, 24.09: «мы очень
        // много вещей сломали, хоть и может казаться, что они работают»).
        // «Пропускает» — тем более не «напрямую»: это щит секции pass,
        // он держит имя от секций по адресам.
        if (section is null)
            return "десинк: по имени секции нет, по адресам — может сработать";

        return section.IsPassThrough
            ? "десинк: пресет пропускает — щит"
            : $"десинк: {Technique(section)}";
    }

    /// <summary>Приёмы секции по порядку, без настроек.</summary>
    private static string Technique(ZapretSection section) =>
        string.Join(" + ", section.DesyncRecipes
            .Select(r => r.IndexOf(':') is var c && c < 0 ? r : r[..c])
            .Distinct());

    /// <summary>
    /// Имя списка в читаемое название — для заголовка окна рецептов.
    /// </summary>
    /// <remarks>
    /// Путь вида <c>config/lists/discord-media.txt</c> в заголовке «Чем
    /// чинить» выглядел бы вопросом не о том. Человек выбирает маршрут
    /// сервису, а не файлу.
    /// </remarks>
    private static string ServiceName(string listPath)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(listPath);

        return name.Length == 0 ? listPath : name.Replace('-', ' ');
    }

    private static string Describe(RoutingMode mode) => mode switch
    {
        RoutingMode.Direct => "напрямую",
        RoutingMode.Desync => "десинк",
        _ => "через VPN",
    };

    /// <summary>
    /// Предупреждение в окне пути для особых списков адресов (<c>ipset-discord.txt</c>,
    /// <c>discord-voice-net.txt</c>, автопополняемые игровые сети).
    /// </summary>
    internal static string? IpSetDesyncWarning(string? listPath, AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(listPath))
            return null;

        var bare = AddressSectionsOff.Bare(listPath);

        if (string.Equals(bare, "ipset-discord.txt", StringComparison.OrdinalIgnoreCase))
        {
            bool tuneExcluded = settings.Discord is { Active: true, IpFallback: DiscordIpFallbackMode.ExcludeDiscordCloudflare };
            return "Список покрывает 3,4 млн адресов Cloudflare, Google Cloud и Amazon (секция «discord.com (IP fallback)»). "
                + "Свой TCP-рецепт заменит её подделку SYN, на которой держатся сайты Cloudflare и голос Discord"
                + (tuneExcluded ? ", и отменит поправку автонастройки Discord (исключение 162.159.128.0/17)" : string.Empty)
                + ".";
        }

        if (string.Equals(bare, "discord-voice-net.txt", StringComparison.OrdinalIgnoreCase))
        {
            bool tuneVoice = settings.Discord is { Active: true } dt
                && (dt.VoiceIpFallback || !string.IsNullOrWhiteSpace(dt.VoiceFakeBlob));
            return tuneVoice
                ? "Свой UDP-рецепт заменит секцию «Discord voice (IP fallback)» вместе с подделкой из автонастройки Discord; щит «Не трогать UDP» выведет эти сети и из STUN/Discord. Автопополнение новых сетей голоса работает только на пути «Через VPN»."
                : "Свой UDP-рецепт заменит секцию «Discord voice (IP fallback)» на этих подсетях; щит «Не трогать UDP» выведет их и из STUN/Discord. Автопополнение новых сетей голоса работает только на пути «Через VPN».";
        }

        if (string.Equals(bare, "roblox-network.txt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bare, "arc-raiders-network.txt", StringComparison.OrdinalIgnoreCase))
        {
            return "Автопополнение новых адресов игровых серверов работает только на пути «Через VPN» — в режиме «Десинк» используются уже записанные подсети.";
        }

        return null;
    }
}
