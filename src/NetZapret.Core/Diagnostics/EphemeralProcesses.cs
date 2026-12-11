using System.Collections.Concurrent;

namespace NetZapret.Core.Diagnostics;

/// <summary>
/// Реестр временных служебных процессов внутри текущего процесса NetZapret
/// (например, краткоживущих <c>sing-box</c> без TUN из <c>EphemeralSingBoxProxy</c>
/// при замере серверов подписки или проверке достижимости).
/// </summary>
/// <remarks>
/// Отчёт NZ-FB8EB5 (12.12): при замере тысяч серверов одновременно работает 6–8
/// пробных <c>sing-box</c> на локальных портах SOCKS. Без этого реестра
/// <c>Doctor.Orphans</c> объявлял их красной поломкой «Движки без присмотра,
/// держат TUN-адаптер», а <see cref="OtherVpnScan"/> — чужими VPN-клиентами.
/// </remarks>
public static class EphemeralProcesses
{
    private static readonly ConcurrentDictionary<int, byte> Active = new();

    public static void Register(int processId)
    {
        if (processId > 0)
            Active[processId] = 0;
    }

    public static void Unregister(int processId)
    {
        if (processId > 0)
            Active.TryRemove(processId, out _);
    }

    public static bool IsRegistered(int processId) =>
        processId > 0 && Active.ContainsKey(processId);

    public static IReadOnlyCollection<int> Snapshot() => Active.Keys.ToArray();
}
