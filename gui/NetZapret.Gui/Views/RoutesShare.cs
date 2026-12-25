using System.IO;
using System.Windows;
using Microsoft.Win32;
using NetZapret.Core.Rules;
using NetZapret.Proxy;

namespace NetZapret.Gui.Views;

/// <summary>
/// Маршруты файлом на вкладке: сохранить, загрузить, противоречия.
/// </summary>
/// <remarks>
/// <para>
/// До 30.09 здесь была книга маршрутов — свой формат «имя: маршрут»,
/// собиравшийся из правил при сохранении и переводившийся обратно при
/// загрузке. Маршрутами книга не управляла, а перевод отстал: правила
/// для программ при сохранении пропадали, свои списки при загрузке
/// указывали на несуществующий файл. Владелец: делиться самим файлом
/// правил — это одно и то же. Решения — в <see cref="RulesShare"/>,
/// здесь только диалоги.
/// </para>
/// </remarks>
public partial class RoutesView
{
    /// <summary>Сколько строк каждого вида перечислять в вопросе — дальше «и ещё N».</summary>
    private const int ListedInQuestion = 6;

    /// <summary>Краткая подпись про сохранение файла маршрутов — для окна «Настройки маршрутов».</summary>
    private string _saveSummary = string.Empty;

    /// <remarks>Правила, пины и противоречия прочитаны в фоне (<see cref="RoutesData"/>).</remarks>
    private void ShowShare(RoutesData data)
    {
        try
        {
            var rules = data.Rules.Entries;
            var pins = data.Pins;

            var parts = new List<string> { $"Своих маршрутов: {rules.Count}" };

            if (RulesShare.OnOwnLists(rules) is > 0 and var own)
                parts.Add($"своих списков: {own}");

            if (pins.Count > 0)
                parts.Add($"пинов: {pins.Count}");

            _saveSummary = string.Join(" · ", parts);

            var clashes = data.Clashes;

            Clashes.ItemsSource = clashes;
            ClashesBox.Visibility = clashes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            _shadowReport = data.ShadowReport;
            if (_shadowReport.HasConflicts)
            {
                var summaryParts = new List<string> { $"Перекрытий порядка правил: {_shadowReport.Conflicts.Count}" };
                if (_shadowReport.AutoFixableCount > 0)
                    summaryParts.Add($"автопочинка исправит {_shadowReport.AutoFixableCount}");
                if (_shadowReport.Cycles.Count > 0)
                    summaryParts.Add($"взаимных циклов списков: {_shadowReport.Cycles.Count}");

                var first = _shadowReport.Conflicts[0];
                ShadowSummaryText.Text = string.Join(" · ", summaryParts) + $". Например: {first.Reason}";
                AutoFixShadowButton.Visibility = _shadowReport.CanAutoFix ? Visibility.Visible : Visibility.Collapsed;
                ShadowBar.Visibility = Visibility.Visible;
            }
            else
            {
                ShadowBar.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            _saveSummary = "Маршруты не прочитались: " + ex.GetBaseException().Message;
            ClashesBox.Visibility = Visibility.Collapsed;
            ShadowBar.Visibility = Visibility.Collapsed;
        }
    }

    private void SaveRoutesFile(Window? owner = null)
    {
        var source = UserRulesFile.DefaultPath;

        if (!File.Exists(source))
        {
            Status.Text = "Своих маршрутов нет — сохранять нечего.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Куда сохранить маршруты",
            FileName = "netzapret-routes.yaml",
            Filter = "Маршруты NetZapret (*.yaml)|*.yaml|Все файлы|*.*",
        };

        if (dialog.ShowDialog(owner ?? Window.GetWindow(this)) != true)
            return;

        try
        {
            File.Copy(source, dialog.FileName, overwrite: true);

            var rules = UserRulesFile.Load().Entries;
            var own = RulesShare.OnOwnLists(rules);

            Status.Text = $"Сохранено: {rules.Count} маршрутов в {dialog.FileName}."
                + (own > 0 ? $" Правил на свои списки: {own} — их домены в файл не вошли." : string.Empty);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось сохранить: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Загружает чужие маршруты — со спросом и перечнем того, что изменится.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Спрашивает, потому что загрузка заменяет работу месяцев: у владельца
    /// сотня правил, подобранных по одному. Молчаливая замена такого — худшее,
    /// что можно сделать с чужим трудом. Прежде вопрос говорил только
    /// «будут заменены целиком»; теперь — что именно уйдёт и что сменится.
    /// </para>
    /// <para>
    /// Прежний файл перед заменой копируется в runtime: передумал — вернул.
    /// </para>
    /// </remarks>
    private bool _loadingRoutes;

    private async Task LoadRoutesFileAsync(Window? owner = null)
    {
        if (_loadingRoutes)
            return;

        _loadingRoutes = true;

        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "Откуда загрузить маршруты",
                Filter = "Маршруты NetZapret (*.yaml)|*.yaml|Все файлы|*.*",
            };

            if (dialog.ShowDialog(owner ?? Window.GetWindow(this)) != true)
                return;

            // Файл одного маршрута или папки (RouteBundles, 03.11) — загружается
            // как он есть, а не заменяет собой все маршруты.
            if (RouteBundles.Looks(dialog.FileName))
            {
                ImportBundle(dialog.FileName);
                return;
            }

            IReadOnlyList<UserRuleEntry> incoming;

            try
            {
                incoming = RulesShare.Read(dialog.FileName);
            }
            catch (Exception ex)
            {
                Status.Text = "Файл не разобрался — это не маршруты NetZapret? " + ex.GetBaseException().Message;
                return;
            }

            if (incoming.Count == 0)
            {
                Status.Text = "В файле нет ни одного маршрута — загружать нечего.";
                return;
            }

            var current = UserRulesFile.Load().Entries;
            var diff = RulesShare.Compare(current, incoming);

            if (diff.Same)
            {
                Status.Text = "Маршруты в файле совпадают с вашими — менять нечего.";
                return;
            }

            if (!ConfirmDialog.Ask(
                    owner ?? (DependencyObject)this,
                    "Загрузить маршруты из файла?",
                    Question(diff, incoming),
                    "Загрузить",
                    "Отмена",
                    ConfirmTone.Warn))
            {
                return;
            }

            await ApplyFullRulesAsync(incoming);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не удалось загрузить: " + ex.GetBaseException().Message;
        }
        finally
        {
            _loadingRoutes = false;
        }
    }

    /// <summary>Применяет уже подтверждённый список правил из файла (с резервной копией в runtime и перекладкой пинов).</summary>
    private async Task ApplyFullRulesAsync(IReadOnlyList<UserRuleEntry> incoming)
    {
        try
        {
            var current = UserRulesFile.Load().Entries;

            var (backup, pins) = await Task.Run(async () =>
            {
                var bak = RulesShare.Backup();

                var file = UserRulesFile.Load();
                file.ReplaceAll(incoming);
                file.Save();

                // Особые маршруты несут свои пины — они встают в hosts вместе с
                // файлом (решение владельца 13.11).
                IReadOnlyList<string> swapped = RoutePins.PinCount(incoming) + RoutePins.PinCount(current) == 0
                    ? []
                    : RoutePins.SwapBook(current, incoming, await HostsEditor.HasIpV6Async(CancellationToken.None).ConfigureAwait(false));

                foreach (var line in swapped)
                    Journal.Write("маршруты", "загрузка: " + line);

                if (swapped.Count > 0)
                    _ = HostsEditor.FlushDnsAsync();

                return (bak, swapped);
            });

            if (!IsLoaded)
                return;

            Status.Text = $"Загружено: {incoming.Count} маршрутов. Применится при следующем запуске движков."
                + (backup is null ? string.Empty : $" Прежние — в {backup}.")
                + (pins.Count == 0 ? string.Empty : " Пины: " + string.Join("; ", pins.Take(4)) + (pins.Count > 4 ? $" и ещё {pins.Count - 4}." : "."));

            this.Offer("Маршруты загружены");

            Reload();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не удалось загрузить: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Вопрос перед заменой: сколько и что именно.</summary>
    private static string Question(RulesDiff diff, IReadOnlyList<UserRuleEntry> incoming)
    {
        var text = new System.Text.StringBuilder();

        text.AppendLine($"Добавится {diff.Added.Count}, уйдёт {diff.Removed.Count}, изменится {diff.Changed.Count}.");

        Listed(text, "Добавится", diff.Added.Select(RulesShare.Describe).ToList());
        Listed(text, "Уйдёт", diff.Removed.Select(RulesShare.Describe).ToList());
        Listed(text, "Изменится", diff.Changed.Select(c => RulesShare.Describe(c.Before, c.After)).ToList());

        // Правило на список, которого здесь нет, не ловит ничего — молча.
        var missing = RulesShare.MissingLists(incoming);

        if (missing.Count > 0)
        {
            text.AppendLine();
            text.AppendLine($"Списков нет на этой машине ({missing.Count}), и эти правила не будут действовать: "
                + string.Join(", ", missing.Take(ListedInQuestion).Select(RulesShare.NameOf))
                + (missing.Count > ListedInQuestion ? $" и ещё {missing.Count - ListedInQuestion}." : "."));
        }

        // Пины меняют системный hosts — об этом надо сказать до, а не после.
        if (RoutePins.PinCount(incoming) is var pins and > 0)
        {
            text.AppendLine();
            text.AppendLine($"Маршрутов с пином: {pins} — их пины встанут в hosts; пины прежних маршрутов, "
                + "которых в файле нет, снимутся.");
        }

        text.AppendLine();
        text.Append("Ваши маршруты заменятся целиком; прежний файл сохранится копией в runtime.");

        return text.ToString();
    }

    private static void Listed(System.Text.StringBuilder text, string head, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
            return;

        text.AppendLine();
        text.AppendLine(head + ":");

        foreach (var line in lines.Take(ListedInQuestion))
            text.AppendLine("  " + line);

        if (lines.Count > ListedInQuestion)
            text.AppendLine($"  и ещё {lines.Count - ListedInQuestion}");
    }
}
