using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Proxy;

/// <summary>Какую правку правила в <c>rules.user.yaml</c> предлагает автонастройка.</summary>
public enum TuneRuleFixKind
{
    /// <summary>Вернуть выключенную или поставленную «напрямую» адресную часть (<c>ipset-discord.txt</c>) на «десинк».</summary>
    EnableIpFallback,

    /// <summary>Убрать правило «напрямую» или мёртвый пин посредника без строк в hosts, выводящее сервис мимо десинка.</summary>
    RemoveShieldRule,

    /// <summary>Сбросить ручной рецепт на части сервиса («Как в пресете»), чтобы не перебивал пресет или автонастройку.</summary>
    ClearManualRecipe,
}

/// <summary>Конкретная правка правила в <c>rules.user.yaml</c>, которую автонастройка применяет и умеет откатить.</summary>
public sealed record TuneRuleFix(
    TuneRuleFixKind Kind,
    MatchKind Match,
    string Value,
    string Label,
    string Reason);

/// <summary>Конкретная ручная подмена подделки (<see cref="FakeSwap"/>), мешающая сервису или перебивающая автонастройку.</summary>
public sealed record TuneFakeSwapFix(
    string Preset,
    string Section,
    int Slot,
    string Blob,
    string Reason)
{
    public bool Matches(FakeSwap swap) =>
        string.Equals(swap.Preset, Preset, StringComparison.OrdinalIgnoreCase)
        && string.Equals(swap.Section, Section, StringComparison.Ordinal)
        && swap.Slot == Slot;
}

/// <summary>Вспомогательная классификация секций пресета для поиска конфликтующих ручных подмен <see cref="FakeSwap"/>.</summary>
internal static class TuneSwapClassifier
{
    internal enum DiscordSectionKind
    {
        None,
        Updates,
        Main,
        Images,
        VoiceControl,
        Quic,
        IpFallback,
        VoiceUdp,
    }

    internal enum YoutubeSectionKind
    {
        None,
        Site,
        Video,
        Quic,
    }

    internal static DiscordSectionKind ClassifyDiscord(string section)
    {
        if (string.IsNullOrWhiteSpace(section))
            return DiscordSectionKind.None;

        var name = section.Trim();

        if (name.Contains("Голосовые звонки", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Discord voice", StringComparison.OrdinalIgnoreCase))
        {
            return DiscordSectionKind.VoiceUdp;
        }

        if (name.Contains("discord.media", StringComparison.OrdinalIgnoreCase))
            return DiscordSectionKind.VoiceControl;

        if (name.Equals("updates.discord.com", StringComparison.OrdinalIgnoreCase)
            || name.Contains("обновления", StringComparison.OrdinalIgnoreCase) && name.Contains("Discord", StringComparison.OrdinalIgnoreCase))
        {
            return DiscordSectionKind.Updates;
        }

        if (name.Equals("discord (images)", StringComparison.OrdinalIgnoreCase))
            return DiscordSectionKind.Images;

        if (name.Equals("discord.com (IP fallback)", StringComparison.OrdinalIgnoreCase))
            return DiscordSectionKind.IpFallback;

        if (name.Equals("discord.com (QUIC по имени)", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Discord UDP", StringComparison.OrdinalIgnoreCase))
        {
            return DiscordSectionKind.Quic;
        }

        if (name.Equals("discord.com", StringComparison.OrdinalIgnoreCase)
            || (name.Contains("Discord", StringComparison.OrdinalIgnoreCase) && name.Contains("сайт", StringComparison.OrdinalIgnoreCase)))
        {
            return DiscordSectionKind.Main;
        }

        return DiscordSectionKind.None;
    }

    internal static YoutubeSectionKind ClassifyYoutube(string section)
    {
        if (string.IsNullOrWhiteSpace(section))
            return YoutubeSectionKind.None;

        var name = section.Trim();

        if (name.Contains("youtube", StringComparison.OrdinalIgnoreCase)
            && name.Contains("QUIC", StringComparison.OrdinalIgnoreCase))
        {
            return YoutubeSectionKind.Quic;
        }

        if (name.Contains("googlevideo", StringComparison.OrdinalIgnoreCase))
            return YoutubeSectionKind.Video;

        if (name.Equals("youtube.com (интерфейс)", StringComparison.OrdinalIgnoreCase)
            || (name.Contains("YouTube", StringComparison.OrdinalIgnoreCase) && name.Contains("сайт", StringComparison.OrdinalIgnoreCase)))
        {
            return YoutubeSectionKind.Site;
        }

        return YoutubeSectionKind.None;
    }
}
