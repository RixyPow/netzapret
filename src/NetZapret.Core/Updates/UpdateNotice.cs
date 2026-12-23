namespace NetZapret.Core.Updates;

/// <summary>
/// Найденное при запуске обновление — для карточки на «Главной» и точки у «Ещё».
/// </summary>
/// <remarks>
/// <para>
/// Выключатель «Искать обновления при запуске» с удаления консоли 23.09
/// не делал ничего: проверяла при запуске она, окно — только по кнопке
/// в «Ещё». Человек на 0.7.1 узнал бы о 0.7.2, лишь зайдя туда сам.
/// </para>
/// <para>
/// Решение владельца 23.09: карточка на «Главной» и точка у пункта «Ещё»,
/// без уведомлений Windows — выпуски выходят часто, и звать о каждом
/// из трея было бы назойливо. Установка — по-прежнему отдельным действием.
/// </para>
/// </remarks>
public static class UpdateNotice
{
    private static ReleaseInfo? _available;

    /// <summary>Новее установленной; <c>null</c> — не искали или ставить нечего.</summary>
    public static ReleaseInfo? Available
    {
        get => Volatile.Read(ref _available);
        private set
        {
            Volatile.Write(ref _available, value);
            Changed?.Invoke();
        }
    }

    /// <summary>Нашлось или пропало обновление. Зовётся не из окна — переходить в его поток самим.</summary>
    public static event Action? Changed;

    /// <summary>
    /// Спрашивает GitHub, если это разрешено настройками; при недоступности прямой сети
    /// повторяет через работающий туннель (<paramref name="tunnelProvider"/>).
    /// </summary>
    /// <returns>Найденный выпуск с GitHub (даже если он не новее), либо <c>null</c>, если проверка выключена или сеть не ответила.</returns>
    public static async Task<ReleaseInfo?> CheckAsync(
        AppSettings settings,
        CancellationToken cancellationToken,
        Func<System.Net.IWebProxy?>? tunnelProvider = null)
    {
        if (!settings.CheckForUpdates)
            return null;

        var release = await UpdateCheck.LatestAsync(cancellationToken, tunnelProvider).ConfigureAwait(false);
        Remember(release);
        return release;
    }

    /// <summary>
    /// Запоминает ответ GitHub — и проверки при запуске, и кнопки «Проверить»:
    /// точка у «Ещё» и карточка должны знать о находке, откуда бы та ни пришла.
    /// </summary>
    /// <remarks>Не ответил — прежняя находка остаётся: молчание сети не отменяет выпуск.</remarks>
    public static void Remember(ReleaseInfo? release)
    {
        if (release is null)
            return;

        Available = UpdateCheck.IsNewer(release.Version, UpdateCheck.Current) ? release : null;
    }

    /// <summary>
    /// Ставить ли найденное при запуске обновление без вопроса (<see cref="AppSettings.AutoInstallUpdates"/>).
    /// </summary>
    /// <remarks>
    /// Только тому, кто прошёл мастер: до его конца человек выбор ещё не сделал.
    /// Пропущенную версию — нет: «Пропустить» сильнее общего согласия.
    /// </remarks>
    public static bool ShouldInstallAtStart(ReleaseInfo? release, AppSettings settings) =>
        settings.AutoInstallUpdates
        && settings.CheckForUpdates
        && settings.OnboardingDone
        && release is not null
        && UpdateCheck.IsNewer(release.Version, UpdateCheck.Current)
        && ShouldOffer(release, settings);

    /// <summary>Показывать ли карточку: есть новее и о нём не сказали «не сейчас».</summary>
    public static bool ShouldOffer(ReleaseInfo? release, AppSettings settings) =>
        release is not null
        && !string.Equals(release.Version, settings.DismissedUpdate, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Главное из «Что нового» — заголовки первых пунктов «Нового».
    /// </summary>
    /// <remarks>
    /// Чейнджлог пишется так, что каждый пункт начинается с полужирной
    /// фразы (CLAUDE.md, «Чейнджлог»): её одной хватает, чтобы решить,
    /// стоит ли обновляться, а целиком примечания открываются по ссылке.
    /// С 0.14.0 «Новое» есть у каждого раздела программы — берутся по порядку
    /// разделов, а он по важности. Нет «Нового» вовсе — первые полужирные
    /// фразы вообще.
    /// </remarks>
    public static IReadOnlyList<string> Highlights(string? notes, int count = 3)
    {
        var fresh = new List<string>();
        var any = new List<string>();
        var change = NotesChange.None;

        foreach (var block in ReleaseNotesText.Parse(notes))
        {
            if (block.Kind == NotesBlockKind.Heading)
            {
                change = NotesCategories.ChangeOf(block.Plain);
                continue;
            }

            if (block.Spans.FirstOrDefault(s => s.Bold) is not { } lead)
                continue;

            var text = lead.Text.Trim().TrimEnd('.', ':');

            if (text.Length == 0)
                continue;

            any.Add(text);

            if (change == NotesChange.Added)
                fresh.Add(text);
        }

        return (fresh.Count > 0 ? fresh : any).Take(count).ToList();
    }

    /// <summary>Страница выпуска в браузере (GitHub или зеркало Codeberg) — примечания целиком.</summary>
    public static string PageOf(ReleaseInfo release) =>
        !string.IsNullOrWhiteSpace(release.PageUrl)
        && Uri.TryCreate(release.PageUrl, UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, UpdateCheck.MirrorHost, StringComparison.OrdinalIgnoreCase))
            ? release.PageUrl
            : $"https://github.com/{UpdateCheck.Repository}/releases/tag/{Uri.EscapeDataString(release.Tag)}";
}
