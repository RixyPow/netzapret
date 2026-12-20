using System.Windows;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>
/// «Добавить списком» (идея №14, владелец 19.10: «делай»): несколько сайтов
/// разом, один путь, по желанию — в папку.
/// </summary>
/// <remarks>
/// Два входа: вставка нескольких строк в поле поиска и пункт «Списком…»
/// в «Добавить правило». Поле однострочное, и вставленный список прежде
/// обрезался до первой строки — человек не видел, что остальное пропало.
/// </remarks>
public partial class RoutesView
{
    /// <summary>Подмена открытия диалога в тестах, чтобы проверять отложенный вызов вне PastingEvent.</summary>
    internal Action<string>? OpenListForTests { get; set; }

    /// <summary>Вставка в поле поиска: список — в окно, одно имя — как прежде.</summary>
    private void OnSearchPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || !RouteListInput.IsList(text))
            return;

        e.CancelCommand();

        // ShowDialog внутри DataObject.PastingEvent роняет окно с InvalidOperationException
        // (отчёт NZ-DD8569, 12.12): TextEditorCopyPaste._DoPaste держит Dispatcher.DisableProcessing(),
        // пока не выйдет из обработчика события. Открываем окно на следующем тике диспетчера.
        Dispatcher.BeginInvoke(() =>
        {
            if (OpenListForTests is { } hook)
                hook(text);
            else
                AddList(text);
        });
    }

    private void AddList(string text)
    {
        OpenAddWindow(RouteAddTab.Site, initialText: text);
    }

    private void ApplySiteList(
        RouteListPlan plan,
        RoutingMode mode,
        string? targetFolder,
        string? recipe = null,
        bool prepend = true,
        bool asHostList = false,
        string? listName = null,
        string? dns = null)
    {
        _addInto = null;

        try
        {
            var file = UserRulesFile.Load();
            var appliedRecipe = mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(recipe) ? recipe.Trim() : null;
            var appliedDns = plan.Sites.Count > 0 && !string.IsNullOrWhiteSpace(dns) ? dns.Trim() : null;

            IReadOnlyList<(MatchKind Match, string Value)> written;
            RouteHostListWriteResult? hostListResult = null;

            if (asHostList && !string.IsNullOrWhiteSpace(listName))
            {
                hostListResult = RouteListInput.WriteAsHostList(
                    plan,
                    listName,
                    mode,
                    file,
                    appliedRecipe,
                    appliedDns,
                    prepend: prepend);

                written = hostListResult is not null
                    ? [(MatchKind.HostList, hostListResult.Path)]
                    : [];
            }
            else
            {
                written = RouteListInput.Write(plan, mode, file, appliedRecipe, prepend: prepend, dns: appliedDns);
            }

            file.Save();

            if (targetFolder is { } folder)
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                var moved = settings.RouteFolders;

                foreach (var (match, value) in written)
                {
                    var key = match == MatchKind.Ip
                        ? RouteKeys.Make(RouteKeys.Subnet, value)
                        : RouteKeys.Make(RouteKeys.Own, value);

                    moved = RouteFolders.Move(moved, key, folder, null);
                }

                (settings with { RouteFolders = moved }).Save(AppSettings.DefaultPath);
                _open.Add(folder);
            }

            Search.Text = string.Empty;
            Reload();

            var recipeNote = appliedRecipe is not null && plan.Sites.Count > 0
                ? $" ({RecipeCatalog.Find(appliedRecipe)?.Title ?? appliedRecipe})"
                : string.Empty;

            var path = mode switch
            {
                RoutingMode.Proxy => "через VPN",
                RoutingMode.Desync => "десинк" + recipeNote,
                _ => "напрямую",
            };

            if (hostListResult is not null)
            {
                Status.Text = (hostListResult.AppendedToExisting
                        ? $"Дописано в список «{hostListResult.Name}» (+{hostListResult.AddedEntries}) → {path}"
                        : $"Создан список «{hostListResult.Name}» ({hostListResult.AddedEntries} записей) → {path}")
                    + (targetFolder is { } shown ? $", в папке «{shown}»" : string.Empty)
                    + ". Применится при следующем запуске движков.";

                this.Offer(hostListResult.AppendedToExisting
                    ? $"Обновлён список «{hostListResult.Name}»"
                    : $"Создан список «{hostListResult.Name}»");
            }
            else
            {
                Status.Text = $"Записано {plan.Count} → {path}"
                    + (targetFolder is { } shown ? $", в папке «{shown}»" : string.Empty)
                    + ". Путь отдельного сайта меняется в его строке. Применится при следующем запуске движков.";

                this.Offer($"Добавлено маршрутов: {plan.Count}");
            }
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }
}
