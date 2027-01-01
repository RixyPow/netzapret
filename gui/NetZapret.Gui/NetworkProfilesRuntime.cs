using NetZapret.Core;
using NetZapret.Core.Profiles;
using NetZapret.Proxy;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>Результат операции с сетевыми профилями в окне или трее.</summary>
internal sealed record ProfileUiOutcome(
    bool Ok,
    string Message,
    bool ChangedConfig = false,
    IReadOnlyList<string>? PinNotes = null);

/// <summary>
/// Координатор переключения и управления сетевыми профилями для всех разделов GUI и трея.
/// </summary>
/// <remarks>
/// Сериализует операции через семафор, переносит дисковый I/O и перекладку пинов <c>hosts</c>
/// в фоновый поток, сбрасывает кэши «Главной», уведомляет <see cref="PendingChangesService"/>
/// и рассылает событие <see cref="Changed"/> открытым окнам.
/// </remarks>
internal static class NetworkProfilesRuntime
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Срабатывает после любого изменения списка профилей или активного профиля.</summary>
    public static event Action? Changed;

    /// <summary>Уведомляет подписчиков GUI (например, после отката профиля в виджете изменений).</summary>
    public static void NotifyChanged() => Changed?.Invoke();

    public static Task<ProfileUiOutcome> SwitchAsync(
        string targetId,
        bool restartEnginesIfRunning = false,
        string sourceLabel = "вкладка «Маршруты»") =>
        RunSerializedAsync(async () =>
        {
            var result = await Task.Run(() => NetworkProfileStore.Switch(targetId)).ConfigureAwait(false);
            if (!result.Changed)
                return new ProfileUiOutcome(true, $"Профиль «{result.Active.Name}» уже активен.");

            var pinNotes = await ApplyPostSwitchAsync(result, restartEnginesIfRunning, sourceLabel).ConfigureAwait(false);
            return new ProfileUiOutcome(
                Ok: true,
                Message: BuildSwitchMessage(result.Active.Name, restartEnginesIfRunning, pinNotes),
                ChangedConfig: true,
                PinNotes: pinNotes);
        });

    public static Task<ProfileUiOutcome> CreateAsync(string name, bool copyCurrent, bool switchToNew = true) =>
        RunSerializedAsync(async () =>
        {
            var (created, switched) = await Task.Run(() => NetworkProfileStore.Create(name, copyCurrent, switchToNew)).ConfigureAwait(false);

            IReadOnlyList<string> pinNotes = [];
            bool configChanged = false;

            if (switched is { Changed: true })
            {
                // Копия текущего профиля имеет те же настройки и правила — пины и конфиг движков не меняются.
                if (!copyCurrent)
                {
                    pinNotes = await ApplyPostSwitchAsync(switched, restartEnginesIfRunning: false, "новый профиль").ConfigureAwait(false);
                    configChanged = true;
                }
                else
                {
                    Views.StatusView.ClearReadCaches();
                    PendingChangesService.Current.NotifyChanged();
                    Journal.Write("профили", $"создан профиль «{created.Name}» (копия «{switched.Previous.Name}»)");
                    NotifyChanged();
                }
            }
            else
            {
                Journal.Write("профили", $"создан профиль «{created.Name}»");
                NotifyChanged();
            }

            var message = switchToNew
                ? (configChanged
                    ? BuildSwitchMessage(created.Name, restarted: false, pinNotes, createdPrefix: true)
                    : $"Создан и выбран профиль «{created.Name}».")
                : $"Создан профиль «{created.Name}».";

            return new ProfileUiOutcome(true, message, configChanged, pinNotes);
        });

    public static Task<ProfileUiOutcome> DuplicateAsync(string sourceId, string newName, bool switchToNew = true) =>
        RunSerializedAsync(async () =>
        {
            var (created, switched) = await Task.Run(() => NetworkProfileStore.Duplicate(sourceId, newName, switchToNew)).ConfigureAwait(false);

            IReadOnlyList<string> pinNotes = [];
            bool configChanged = false;

            if (switched is { Changed: true })
            {
                bool sameAsPrevious = string.Equals(switched.Previous.Id, sourceId, StringComparison.OrdinalIgnoreCase);
                if (!sameAsPrevious)
                {
                    pinNotes = await ApplyPostSwitchAsync(switched, restartEnginesIfRunning: false, "дублирование профиля").ConfigureAwait(false);
                    configChanged = true;
                }
                else
                {
                    Views.StatusView.ClearReadCaches();
                    PendingChangesService.Current.NotifyChanged();
                    Journal.Write("профили", $"создана копия «{created.Name}» профиля «{switched.Previous.Name}»");
                    NotifyChanged();
                }
            }
            else
            {
                Journal.Write("профили", $"создана копия профиля «{created.Name}»");
                NotifyChanged();
            }

            var message = switchToNew
                ? (configChanged
                    ? BuildSwitchMessage(created.Name, restarted: false, pinNotes, createdPrefix: true)
                    : $"Создана и выбрана копия «{created.Name}».")
                : $"Создана копия «{created.Name}».";

            return new ProfileUiOutcome(true, message, configChanged, pinNotes);
        });

    public static Task<ProfileUiOutcome> RenameAsync(string id, string newName) =>
        RunSerializedAsync(async () =>
        {
            var updated = await Task.Run(() => NetworkProfileStore.Rename(id, newName)).ConfigureAwait(false);
            Journal.Write("профили", $"переименован профиль → «{updated.Name}»");
            NotifyChanged();
            return new ProfileUiOutcome(true, $"Профиль переименован в «{updated.Name}».");
        });

    public static Task<ProfileUiOutcome> DeleteAsync(string id, string displayName) =>
        RunSerializedAsync(async () =>
        {
            var switched = await Task.Run(() => NetworkProfileStore.Delete(id)).ConfigureAwait(false);
            IReadOnlyList<string> pinNotes = [];
            bool configChanged = false;

            if (switched is { Changed: true })
            {
                pinNotes = await ApplyPostSwitchAsync(switched, restartEnginesIfRunning: false, "удаление профиля").ConfigureAwait(false);
                configChanged = true;
            }
            else
            {
                Journal.Write("профили", $"удалён профиль «{displayName}»");
                NotifyChanged();
            }

            var message = switched is { Changed: true }
                ? $"Профиль «{displayName}» удалён. Активен «{switched.Active.Name}»."
                  + (EngineControl.IsRunning ? " Перезапустите движки, чтобы применить." : string.Empty)
                  + FormatPinSuffix(pinNotes)
                : $"Профиль «{displayName}» удалён.";

            return new ProfileUiOutcome(true, message, configChanged, pinNotes);
        });

    public static Task<ProfileUiOutcome> ImportAsync(ProfileImportPreview preview, string name, bool switchToNew = true) =>
        RunSerializedAsync(async () =>
        {
            var (imported, switched) = await Task.Run(() => NetworkProfileStore.Import(preview, name, switchToNew)).ConfigureAwait(false);
            IReadOnlyList<string> pinNotes = [];
            bool configChanged = false;

            if (switched is { Changed: true })
            {
                pinNotes = await ApplyPostSwitchAsync(switched, restartEnginesIfRunning: false, "импорт профиля").ConfigureAwait(false);
                configChanged = true;
            }
            else
            {
                Journal.Write("профили", $"импортирован профиль «{imported.Name}»");
                NotifyChanged();
            }

            var message = switchToNew
                ? $"Профиль «{imported.Name}» импортирован и выбран."
                  + (EngineControl.IsRunning ? " Перезапустите движки, чтобы применить." : string.Empty)
                  + FormatPinSuffix(pinNotes)
                : $"Профиль «{imported.Name}» импортирован.";

            return new ProfileUiOutcome(true, message, configChanged, pinNotes);
        });

    public static Task<ProfileUiOutcome> ExportAsync(string id, string destinationPath) =>
        RunSerializedAsync(async () =>
        {
            var exported = await Task.Run(() => NetworkProfileStore.Export(id, destinationPath)).ConfigureAwait(false);
            Journal.Write("профили", $"экспорт профиля «{exported.Name}» ({exported.Rules.Count} маршрутов)");
            return new ProfileUiOutcome(true, $"Профиль «{exported.Name}» сохранён в {destinationPath}.");
        });

    private static async Task<IReadOnlyList<string>> ApplyPostSwitchAsync(
        ProfileSwitchResult result,
        bool restartEnginesIfRunning,
        string sourceLabel)
    {
        IReadOnlyList<string> pinNotes = [];

        if (RoutePins.PinCount(result.PreviousRules) + RoutePins.PinCount(result.ActiveRules) > 0)
        {
            try
            {
                bool hasIpV6 = await HostsEditor.HasIpV6Async(CancellationToken.None).ConfigureAwait(false);
                pinNotes = RoutePins.SwapBook(result.PreviousRules, result.ActiveRules, hasIpV6);

                foreach (var line in pinNotes)
                    Journal.Write("профили", "пины: " + line);

                if (pinNotes.Count > 0)
                    _ = HostsEditor.FlushDnsAsync();
            }
            catch (Exception ex)
            {
                Journal.Write("профили", "пины не обновились: " + ex.GetBaseException().Message);
            }
        }

        Views.StatusView.ClearReadCaches();

        if (result.PreviousSettings.TelegramProxyAlways != result.ActiveSettings.TelegramProxyAlways
            || (result.ActiveSettings.TelegramProxyAlways
                && result.PreviousSettings.TelegramProxy != result.ActiveSettings.TelegramProxy))
        {
            EngineControl.SyncTelegramProxy();
        }

        Journal.Write("профили", $"{sourceLabel}: «{result.Previous.Name}» → «{result.Active.Name}»");

        if (restartEnginesIfRunning && EngineControl.IsRunning)
        {
            NotifyChanged();
            await EngineControl.RestartAsync($"{sourceLabel}: профиль «{result.Active.Name}»", CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            PendingChangesService.Current.NotifyChanged();
            NotifyChanged();
        }

        return pinNotes;
    }

    private static string BuildSwitchMessage(
        string activeName,
        bool restarted,
        IReadOnlyList<string> pinNotes,
        bool createdPrefix = false)
    {
        var head = createdPrefix
            ? $"Создан и выбран профиль «{activeName}»."
            : $"Выбран профиль «{activeName}».";

        var tail = restarted
            ? " Движки перезапущены."
            : EngineControl.IsRunning
                ? " Перезапустите движки, чтобы применить."
                : string.Empty;

        return head + tail + FormatPinSuffix(pinNotes);
    }

    private static string FormatPinSuffix(IReadOnlyList<string> pinNotes) =>
        pinNotes.Count == 0
            ? string.Empty
            : " Пины: " + string.Join("; ", pinNotes.Take(3))
              + (pinNotes.Count > 3 ? $" и ещё {pinNotes.Count - 3}." : ".");

    private static async Task<ProfileUiOutcome> RunSerializedAsync(Func<Task<ProfileUiOutcome>> work)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new ProfileUiOutcome(false, ex.GetBaseException().Message);
        }
        finally
        {
            Gate.Release();
        }
    }
}
