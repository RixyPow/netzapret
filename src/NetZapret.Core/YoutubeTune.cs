namespace NetZapret.Core;

/// <summary>Симптомы YouTube, которые пользователь отмечает на шаге 1 автонастройки.</summary>
[Flags]
public enum YoutubeSymptoms
{
    None = 0,

    /// <summary>Не открывается сам сайт youtube.com.</summary>
    SiteBroken = 1 << 0,

    /// <summary>Не грузятся превью роликов или аватарки (i.ytimg.com, yt3.ggpht.com).</summary>
    ThumbnailsBroken = 1 << 1,

    /// <summary>Популярные ролики виснут / вечная загрузка (кэш провайдера, QUIC).</summary>
    PopularStall = 1 << 2,

    /// <summary>Редкие/старые ролики, перемотка или 1080p–4K тормозят (зарубежные узлы, малое окно).</summary>
    RareOrSlow = 1 << 3,

    /// <summary>Стримы долго стартуют или фризят.</summary>
    StreamsFreeze = 1 << 4,
}

/// <summary>
/// Настройка десинка для YouTube — итог автонастройки на вкладке «Десинк»
/// (<c>YoutubeTuner</c>), поверх любого пресета Universal (<c>YoutubeAddon</c>).
/// </summary>
/// <remarks>
/// До 14.11 рецепт узлов видео жил только в отдельном пресете «Universal V13 YT FIX».
/// С 14.12 расширена по аналогии с <see cref="DiscordTune"/>: поверх любого пресета
/// (включая V14 / V14 Lite) может подбирать TCP-рецепты сайта, превью и узлов видео,
/// менять образец подделки QUIC, точечно подстраивать параметры <c>nz_first2</c>
/// (<c>far</c>, <c>always</c>, <c>resetafter</c>, <c>scale=1</c>, доп. подсети) и
/// помнить поставленный пин сервиса <c>youtube</c> для чистого отката.
/// </remarks>
public sealed record YoutubeTune
{
    /// <summary>Рецепт узлов видео: малое окно по надобности и сброс зависшего соединения (для пресетов без него).</summary>
    public bool Nodes { get; init; }

    /// <summary>Малое окно вдвое шире (множитель 1, до 131 КБ) — ценой перехвата подтверждений.</summary>
    public bool Doubled { get; init; }

    /// <summary>Задержка в мс, выше которой группе узлов прощается первый срез.</summary>
    public int FarMs { get; init; } = 35;

    /// <summary>QUIC к зарубежным узлам видео выбрасывать: плеер сразу идёт по TCP, не ждёт.</summary>
    public bool DropQuic { get; init; }

    /// <summary>
    /// Усилить QUIC YouTube подделкой заголовка QUIC v2 после <c>fake</c>
    /// (<c>nz-quic-upgrade.lua</c>, Flowseal 2.0.0) — когда QUIC живой, но с потерями.
    /// </summary>
    public bool QuicUpgrade { get; init; }

    /// <summary>Симптомы, отмеченные пользователем на шаге 1.</summary>
    public YoutubeSymptoms Symptoms { get; init; }

    /// <summary>Подобранный рецепт каталога для сайта <c>youtube.com</c> (<c>youtube.txt</c>); <c>null</c> — как в пресете.</summary>
    public string? SiteRecipeId { get; init; }

    /// <summary>Подобранный рецепт каталога для превью <c>i.ytimg.com</c> (<c>i-ytimg.txt</c>); <c>null</c> — как в пресете.</summary>
    public string? ThumbnailsRecipeId { get; init; }

    /// <summary>Подобранный рецепт каталога для узлов видео <c>googlevideo.com</c> (<c>googlevideo.txt</c>); <c>null</c> — как в пресете.</summary>
    public string? VideoRecipeId { get; init; }

    /// <summary>Замена образца подделки QUIC в секциях YouTube (имя файла <c>.bin</c> из <c>bin/</c>); <c>null</c> — как в пресете.</summary>
    public string? QuicFakeBlob { get; init; }

    /// <summary>IP кэша провайдера, к которому нужно выбросить мёртвый QUIC (когда по TCP кэш жив).</summary>
    public string? DropCacheQuicIp { get; init; }

    /// <summary>Переопределить порог <c>far</c> (мс) в <c>nz_first2</c> поверх пресета (в т. ч. V14); <c>null</c> — не менять.</summary>
    public int? OverrideFarMs { get; init; }

    /// <summary>Малое окно сразу (<c>nz_first2:syn:always</c>) без 1 с ожидания сброса — для сетей с наглухо закрытыми узлами.</summary>
    public bool AlwaysSmallWindow { get; init; }

    /// <summary>Порог сброса <c>resetafter</c> (с) в <c>nz_first2:reset</c> (например 1,6 с для медленных вечерних сетей); <c>null</c> — 1 с.</summary>
    public double? ResetAfterSeconds { get; init; }

    /// <summary>Убрать удвоение окна (<c>scale=1</c> и <c>--wf-tcp-empty=1</c>) на пресете V14, когда пинг мал и хватает 64 КБ.</summary>
    public bool DisableDoubled { get; init; }

    /// <summary>Дополнительные CIDR (например <c>192.178.0.0/16</c>) в запасную секцию <c>nz_first2:syn</c> (для превью/сайта под IP-фильтром).</summary>
    public IReadOnlyList<string>? ExtraWindowCidrs { get; init; }

    /// <summary>ID пина сервиса, поставленного автонастройкой (например <c>youtube</c>) — для чистого отката.</summary>
    public string? AppliedServicePin { get; init; }

    /// <summary>Когда мерили.</summary>
    public DateTime? Measured { get; init; }

    /// <summary>Итог замера одной строкой — для карточки «Десинка».</summary>
    public string? Summary { get; init; }

    /// <summary>Меняет ли настройка что-нибудь в строке winws2.</summary>
    public bool Active =>
        Nodes
        || DropQuic
        || QuicUpgrade
        || !string.IsNullOrWhiteSpace(SiteRecipeId)
        || !string.IsNullOrWhiteSpace(ThumbnailsRecipeId)
        || !string.IsNullOrWhiteSpace(VideoRecipeId)
        || !string.IsNullOrWhiteSpace(QuicFakeBlob)
        || !string.IsNullOrWhiteSpace(DropCacheQuicIp)
        || OverrideFarMs is not null
        || AlwaysSmallWindow
        || ResetAfterSeconds is not null
        || DisableDoubled
        || (ExtraWindowCidrs is { Count: > 0 });
}
