using NetZapret.Core.Services;

namespace NetZapret.Core.Rules;

/// <summary>
/// Разовый перевод части «Звук голоса (адреса)» (<c>config/lists/discord-voice-net.txt</c>)
/// с прежнего «десинка» на «напрямую» (09.12).
/// </summary>
/// <remarks>
/// До появления отдельной секции <c>Discord voice (IP fallback)</c> в пресете выбор «десинк»
/// для этой части фактически работал как «напрямую» (мимо VPN, с подделкой только стартовых
/// пакетов STUN / IP Discovery). Перевод на «напрямую» сохраняет прежнее поведение у всех,
/// кто не выбирал «через VPN», а новая секция включается только осознанным выбором «десинк».
/// </remarks>
public static class DiscordVoiceDirectOnce
{
    /// <summary>
    /// Переводит явное пользовательское правило <c>discord-voice-net.txt → desync</c>
    /// в <c>direct</c>, если миграция ещё не выполнялась.
    /// </summary>
    /// <returns><c>true</c>, если правило в <paramref name="rulesPath"/> было изменено.</returns>
    public static bool MigrateOnce(string settingsPath, string rulesPath)
    {
        var settings = AppSettings.Load(settingsPath);

        if (settings.DiscordVoiceDirectReset == true)
            return false;

        bool changed = false;

        if (File.Exists(rulesPath))
        {
            var file = UserRulesFile.Load(rulesPath);
            var updated = new List<UserRuleEntry>(file.Entries.Count);

            foreach (var entry in file.Entries)
            {
                if (entry.Enabled && !entry.Off
                    && entry.Match == MatchKind.IpSet
                    && entry.Matches(DiscordVoiceLearn.ListPath)
                    && entry.Mode == RoutingMode.Desync)
                {
                    updated.Add(entry with { Mode = RoutingMode.Direct, Recipe = null });
                    changed = true;
                }
                else
                {
                    updated.Add(entry);
                }
            }

            if (changed)
            {
                file.ReplaceAll(updated);
                file.Save();
            }
        }

        (settings with { DiscordVoiceDirectReset = true }).Save(settingsPath);
        return changed;
    }
}
