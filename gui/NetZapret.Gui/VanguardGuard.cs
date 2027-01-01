using System.Windows;
using NetZapret.Core;
using NetZapret.Core.Diagnostics;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Предупреждение перед перезапуском движков или обновлением, пока активен Riot Vanguard.
/// </summary>
/// <remarks>
/// По отчёту 04.12 при перезапуске туннеля (<c>sing-box</c> / Wintun) во время или сразу
/// после сессии Valorant драйверы могут застревать в памяти ядра до перезагрузки ПК.
/// Предупреждаем только при поднятых движках с туннелем и активной игре / службе <c>vgc</c>
/// (просто установленный драйвер <c>vgk</c> без запущенной игры не беспокоит человека).
/// </remarks>
internal static class VanguardGuard
{
    /// <summary>Есть ли риск запереть Wintun при остановке или перезапуске движков сейчас.</summary>
    public static bool ShouldWarn(AppSettings settings, bool enginesRunning, VanguardState vanguard) =>
        enginesRunning
        && (settings.NeedsProxy || settings.NeedsDnsEngine)
        && vanguard.Active;

    /// <summary>Текст предупреждения для диалога; <c>null</c> — предупреждать не о чем.</summary>
    public static string? WarningText(VanguardState vanguard)
    {
        if (!vanguard.Active)
            return null;

        var who = vanguard.GameRunning
            ? $"Сейчас запущена игра с Riot Vanguard ({vanguard.GameProcess})."
            : "Сейчас активна служба античита Riot Vanguard (vgc.exe).";

        return who + " Перезапуск или остановка туннеля во время работы античита может "
            + "заблокировать драйверы обхода до полной перезагрузки компьютера.";
    }

    /// <summary>Проверяет текущее состояние и возвращает текст предупреждения, если есть риск.</summary>
    public static string? CurrentWarning()
    {
        if (!EngineControl.IsRunning)
            return null;

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var vanguard = VanguardScan.Detect();

        return ShouldWarn(settings, enginesRunning: true, vanguard)
            ? WarningText(vanguard)
            : null;
    }

    /// <summary>
    /// Спрашивает подтверждение перед перезапуском движков, если сейчас активен Vanguard.
    /// Возвращает <c>true</c>, если можно продолжать.
    /// </summary>
    public static bool ConfirmRestart()
    {
        if (CurrentWarning() is not { } warning)
            return true;

        var answer = MessageBox.Show(
            warning + "\n\nПерезапустить движки сейчас?",
            "NetZapret",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return answer == MessageBoxResult.Yes;
    }
}
