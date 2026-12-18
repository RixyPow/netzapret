namespace NetZapret.Core;

/// <summary>Симптомы неполадок Discord, отмеченные пользователем в автонастройке.</summary>
[Flags]
public enum DiscordSymptoms
{
    None = 0,

    /// <summary>Зависает на запуске или проверке обновлений (<c>updates.discord.com</c>).</summary>
    StartupOrUpdates = 1 << 0,

    /// <summary>Не грузятся чаты, сообщения, API или сайт (<c>discord.com</c>, <c>gateway.discord.gg</c>).</summary>
    ChatOrGateway = 1 << 1,

    /// <summary>Не грузятся картинки, аватарки или вложения (<c>cdn.discordapp.com</c>, <c>media.discordapp.net</c>, <c>images-ext-*</c>).</summary>
    MediaOrImages = 1 << 2,

    /// <summary>Не подключается к голосовому каналу (<c>RTC_CONNECTING</c>, <c>NO_ROUTE</c>).</summary>
    VoiceConnect = 1 << 3,

    /// <summary>Пинг 5000 мс, лаги или обрывы голоса через несколько минут.</summary>
    VoiceUnstable = 1 << 4,
}

/// <summary>Как надстройка автонастройки Discord обращается с QUIC (UDP 443) к Discord.</summary>
public enum DiscordQuicMode
{
    /// <summary>Оставить как в выбранном пресете.</summary>
    Keep = 0,

    /// <summary>Добавить секцию <c>Discord: QUIC по имени</c> поверх пресетов без неё (как в V14).</summary>
    EnsureFake = 1,

    /// <summary>Выбросить QUIC к Discord, чтобы клиент сразу шёл по TCP без пауз.</summary>
    Drop = 2,
}

/// <summary>Поведение адресной секции <c>discord.com (IP fallback)</c> для TCP к адресам Discord.</summary>
public enum DiscordIpFallbackMode
{
    /// <summary>Оставить как в пресете.</summary>
    Keep = 0,

    /// <summary>
    /// Исключить <c>162.159.128.0/17</c> (Cloudflare Discord) из подделки SYN в <c>IP fallback</c>:
    /// на части провайдеров её SYN-подделка глушит TCP к Discord (обсуждение №52), не мешая другим сайтам.
    /// </summary>
    ExcludeDiscordCloudflare = 1,
}

/// <summary>
/// Настройка десинка для Discord — итог автонастройки на вкладке «Десинк»
/// (<c>DiscordTuner</c>), поверх любого пресета (<c>DiscordAddon</c>).
/// </summary>
/// <remarks>
/// Файл пресета не меняется: надстройка применяется при сборке командной строки winws2
/// и в любой момент снимается кнопкой «Снять» или «Откатить».
/// </remarks>
public sealed record DiscordTune
{
    /// <summary>Рецепт каталога для основного Discord (сайт, API, шлюз); <c>null</c> — как в пресете.</summary>
    public string? MainRecipeId { get; init; }

    /// <summary>Рецепт каталога для обновлений (<c>updates.discord.com</c>); <c>null</c> — как в пресете.</summary>
    public string? UpdatesRecipeId { get; init; }

    /// <summary>Применять ли рецепт обновлений также к хосту раздачи <c>stable.dl2.discordapp.net</c>.</summary>
    public bool UpdatesIncludeDownload { get; init; }

    /// <summary>Рецепт каталога для картинок и вложений (<c>discord-images.txt</c>); <c>null</c> — как в пресете.</summary>
    public string? ImagesRecipeId { get; init; }

    /// <summary>Применять ли рецепт картинок также к <c>cdn.discordapp.com</c>.</summary>
    public bool ImagesIncludeCdn { get; init; }

    /// <summary>Рецепт каталога для управляющего канала голоса (<c>*.discord.media</c>); <c>null</c> — как в пресете.</summary>
    public string? VoiceControlRecipeId { get; init; }

    /// <summary>Как обращаться с QUIC (UDP 443) к Discord.</summary>
    public DiscordQuicMode QuicMode { get; init; }

    /// <summary>Поведение <c>discord.com (IP fallback)</c> для сетей 162.159.128.0/17.</summary>
    public DiscordIpFallbackMode IpFallback { get; init; }

    /// <summary>Включить UDP-секцию <c>Discord voice (IP fallback)</c> поверх пресета.</summary>
    public bool VoiceIpFallback { get; init; }

    /// <summary>Подделка (имя файла в <c>bin\</c> или встроенный blob) для голосовых UDP-секций; <c>null</c> — как в пресете.</summary>
    public string? VoiceFakeBlob { get; init; }

    /// <summary>Симптомы, отмеченные пользователем при подборе.</summary>
    public DiscordSymptoms Symptoms { get; init; }

    /// <summary>Когда мерили.</summary>
    public DateTime? Measured { get; init; }

    /// <summary>Идентификаторы пинов сервиса из <c>pin-solutions.yaml</c>, записанных автонастройкой Discord.</summary>
    public IReadOnlyList<string>? AppliedServicePins { get; init; }

    /// <summary>Итог замера одной строкой — для карточки «Десинка».</summary>
    public string? Summary { get; init; }

    /// <summary>Меняет ли настройка что-нибудь в строке winws2.</summary>
    public bool Active =>
        !string.IsNullOrWhiteSpace(MainRecipeId)
        || !string.IsNullOrWhiteSpace(UpdatesRecipeId)
        || !string.IsNullOrWhiteSpace(ImagesRecipeId)
        || !string.IsNullOrWhiteSpace(VoiceControlRecipeId)
        || QuicMode != DiscordQuicMode.Keep
        || IpFallback != DiscordIpFallbackMode.Keep
        || VoiceIpFallback
        || !string.IsNullOrWhiteSpace(VoiceFakeBlob);
}
