using System.Net.Sockets;

namespace NetZapret.Proxy;

/// <summary>
/// Потокобезопасный пул локальных портов для временных процессов <c>sing-box</c>
/// (<see cref="ProxyProbe"/> и <see cref="TunnelReach"/>).
/// </summary>
/// <remarks>
/// <para>
/// До 22.12.2026 (отчёт NZ-F03E89) <see cref="ProxyProbe"/> всегда раздавал фиксированные порты
/// <c>21080 + index</c>. Когда два замера (фоновый <c>StartupSweep</c> и ручной из вкладки VPN)
/// накладывались друг на друга, второй пробник попадал на уже слушающие порты первого и падал
/// за 0–8 мс с <c>socks5: authentication failed</c>. Фиксированный диапазон также мог пересечься
/// с резервом портов Hyper-V / WinNAT (<c>WSAEACCES</c>) или другим локальным процессом.
/// </para>
/// <para>
/// Пул выделяет свободный порт у ОС (либо проверяет предпочтительный, если задан ненулевой)
/// и удерживает его в списке активных до полного завершения процесса <c>sing-box</c>,
/// поэтому параллельные пробы внутри процесса физически не могут получить один и тот же порт.
/// </para>
/// </remarks>
internal sealed class ProbePortPool
{
    public static ProbePortPool Shared { get; } = new();

    private readonly object _sync = new();
    private readonly HashSet<int> _inUse = [];

    /// <summary>Удержание выделенного порта до завершения пробы.</summary>
    public sealed class Lease : IDisposable
    {
        private ProbePortPool? _pool;

        internal Lease(ProbePortPool pool, int port)
        {
            _pool = pool;
            Port = port;
        }

        public int Port { get; }

        public void Dispose()
        {
            var pool = Interlocked.Exchange(ref _pool, null);
            pool?.Release(Port);
        }
    }

    /// <summary>
    /// Выделяет свободный порт на <c>127.0.0.1</c> и бронирует его в пуле до <see cref="Lease.Dispose"/>.
    /// При <paramref name="preferredPort"/> &gt; 0 сначала проверяет его, а если занят,
    /// зарезервирован системой или уже выдан другой пробе — берёт свободный порт у ОС.
    /// </summary>
    public Lease Acquire(
        int preferredPort = 0,
        IReadOnlyCollection<int>? avoid = null,
        Func<int, bool>? isFree = null,
        Func<int>? allocate = null)
    {
        var checkFree = isFree ?? IsLoopbackPortFree;
        var nextFree = allocate ?? EnginePorts.AllocateLoopbackPort;
        var forbidden = BuildAvoidSet(avoid, includeCurrentEnginePorts: isFree is null && allocate is null);

        lock (_sync)
        {
            if (preferredPort is > 0 and <= 65535
                && !forbidden.Contains(preferredPort)
                && !_inUse.Contains(preferredPort)
                && checkFree(preferredPort))
            {
                _inUse.Add(preferredPort);
                return new Lease(this, preferredPort);
            }

            for (int attempt = 0; attempt < 32; attempt++)
            {
                int candidate = nextFree();
                if (candidate is > 0 and <= 65535
                    && !forbidden.Contains(candidate)
                    && !_inUse.Contains(candidate)
                    && (isFree is null || checkFree(candidate)))
                {
                    _inUse.Add(candidate);
                    return new Lease(this, candidate);
                }
            }
        }

        throw new InvalidOperationException("Не удалось выделить свободный локальный порт для пробника.");
    }

    private void Release(int port)
    {
        lock (_sync)
            _inUse.Remove(port);
    }

    private static bool IsLoopbackPortFree(int port) =>
        EnginePorts.ProbeLoopback(port) is null;

    private static HashSet<int> BuildAvoidSet(IReadOnlyCollection<int>? avoid, bool includeCurrentEnginePorts)
    {
        var set = new HashSet<int>
        {
            SingBoxOptions.DefaultHealthPort,
            TunnelStatus.DefaultClashPort,
        };

        if (includeCurrentEnginePorts)
        {
            var current = EnginePorts.Current();
            set.Add(current.HealthPort);
            set.Add(current.ClashPort);
        }

        if (avoid is not null)
        {
            foreach (var port in avoid)
                set.Add(port);
        }

        return set;
    }
}
