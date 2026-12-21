using NetZapret.Core;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>
/// Неизменяемый снимок накопленной истории отката для одной открытой сессии окна автонастройки
/// (чтобы автооткат неудачного второго шага не затирал успешный первый шаг).
/// </summary>
public sealed record TuneSessionSnapshot<TTune>(
    bool HasApplied,
    TTune? InitialTune,
    CaptureWidth? InitialCapture,
    bool CaptureChanged,
    IReadOnlyList<AppliedServicePin> Pins,
    bool HaveIpV6,
    TuneCleanupApplied Cleanup);

/// <summary>
/// Аккумулирует исходное состояние и все побочные правки (<c>hosts</c>, <c>rules.user.yaml</c>,
/// <see cref="FakeSwap"/>, пины сервиса, <see cref="CaptureWidth"/>) за одну открытую сессию окна
/// автонастройки при повторных проходах «Перемерить → Применить».
/// </summary>
/// <remarks>
/// Разделяет два сценария отката: автооткат после неудачного перезамера откатывает только изменения
/// последнего шага и возвращает сессию к снимку <see cref="CaptureSnapshot"/> до этого шага (чтобы не
/// возвращать обратно уже снятые битые <c>hosts</c>/правила с 1-го шага), а ручная кнопка «Откатить»
/// откатывает всю накопленную сессию целиком к состоянию до самого первого применения.
/// </remarks>
public sealed class TuneRollbackSession<TTune>
{
    private bool _hasApplied;
    private TTune? _initialTune;
    private CaptureWidth? _initialCapture;
    private bool _captureChanged;
    private IReadOnlyList<AppliedServicePin> _pins = [];
    private bool _haveIpV6;
    private TuneCleanupApplied _cleanup = TuneCleanupApplied.Empty;

    public bool HasApplied => _hasApplied;

    public TTune? InitialTune => _initialTune;

    public CaptureWidth? InitialCapture => _initialCapture;

    public bool CaptureChanged => _captureChanged;

    public IReadOnlyList<AppliedServicePin> Pins => _pins;

    public bool HaveIpV6 => _haveIpV6;

    public TuneCleanupApplied Cleanup => _cleanup;

    public TuneSessionSnapshot<TTune> CaptureSnapshot() => new(
        _hasApplied,
        _initialTune,
        _initialCapture,
        _captureChanged,
        _pins,
        _haveIpV6,
        _cleanup);

    public void Restore(TuneSessionSnapshot<TTune> snapshot)
    {
        _hasApplied = snapshot.HasApplied;
        _initialTune = snapshot.InitialTune;
        _initialCapture = snapshot.InitialCapture;
        _captureChanged = snapshot.CaptureChanged;
        _pins = snapshot.Pins;
        _haveIpV6 = snapshot.HaveIpV6;
        _cleanup = snapshot.Cleanup;
    }

    /// <summary>
    /// Фиксирует очередной шаг применения в истории сессии, сохраняя исходные значения
    /// до первого шага и объединяя снятые помехи и пины без потери первоисточника.
    /// </summary>
    public void RecordStep(
        TTune? stepPreviousTune,
        CaptureWidth? stepPreviousCapture,
        bool stepChangedCapture,
        IReadOnlyList<AppliedServicePin> stepPins,
        bool stepHaveIpV6,
        TuneCleanupApplied stepCleanup)
    {
        if (!_hasApplied)
        {
            _hasApplied = true;
            _initialTune = stepPreviousTune;
            _initialCapture = stepPreviousCapture;
        }
        else if (_initialCapture is null && stepPreviousCapture is not null)
        {
            _initialCapture = stepPreviousCapture;
        }

        if (stepChangedCapture)
            _captureChanged = true;

        _pins = TuneSessionMerge.MergePins(_pins, stepPins);
        if (stepPins.Count > 0 && stepHaveIpV6)
            _haveIpV6 = true;

        _cleanup = TuneSessionMerge.MergeCleanup(_cleanup, stepCleanup);
    }

    public void Reset()
    {
        _hasApplied = false;
        _initialTune = default;
        _initialCapture = null;
        _captureChanged = false;
        _pins = [];
        _haveIpV6 = false;
        _cleanup = TuneCleanupApplied.Empty;
    }
}

/// <summary>Чистые функции слияния снимков отката между несколькими шагами применения в одной сессии.</summary>
public static class TuneSessionMerge
{
    /// <summary>
    /// Объединяет два снимка чистки помех (<paramref name="first"/> был применён раньше
    /// <paramref name="second"/>): сохраняет самый ранний бэкап <c>hosts</c>, самые ранние исходные
    /// записи каждого изменённого правила <c>rules.user.yaml</c> и удалённые <see cref="FakeSwap"/> без дублей.
    /// </summary>
    public static TuneCleanupApplied MergeCleanup(TuneCleanupApplied first, TuneCleanupApplied second)
    {
        if (!first.Any)
            return second;
        if (!second.Any)
            return first;

        var hosts = new List<RemovedForeignHost>(first.RemovedForeignHosts.Count + second.RemovedForeignHosts.Count);
        var seenHosts = new HashSet<(string Address, string Name)>(AddressNameComparer.Instance);
        foreach (var item in first.RemovedForeignHosts)
        {
            if (seenHosts.Add((item.Address, item.Name.TrimEnd('.'))))
                hosts.Add(item);
        }

        foreach (var item in second.RemovedForeignHosts)
        {
            if (seenHosts.Add((item.Address, item.Name.TrimEnd('.'))))
                hosts.Add(item);
        }

        var rules = new List<AppliedRuleFix>(first.AppliedRuleFixes.Count + second.AppliedRuleFixes.Count);
        rules.AddRange(first.AppliedRuleFixes);
        foreach (var item in second.AppliedRuleFixes)
        {
            // Если правило уже правилось на более раннем шаге, держим самое первое Previous,
            // чтобы ручной откат вернул состояние до начала всей сессии, а не промежуточное.
            bool alreadyTracked = rules.Any(r =>
                r.Previous.Match == item.Previous.Match
                && r.Previous.Matches(item.Previous.Value));
            if (!alreadyTracked)
                rules.Add(item);
        }

        var swaps = new List<FakeSwap>(first.RemovedFakeSwaps.Count + second.RemovedFakeSwaps.Count);
        swaps.AddRange(first.RemovedFakeSwaps);
        foreach (var swap in second.RemovedFakeSwaps)
        {
            bool exists = swaps.Any(s =>
                string.Equals(s.Preset, swap.Preset, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Section, swap.Section, StringComparison.Ordinal)
                && s.Slot == swap.Slot);
            if (!exists)
                swaps.Add(swap);
        }

        return new TuneCleanupApplied(
            hosts,
            first.HostsBackup ?? second.HostsBackup,
            rules,
            swaps);
    }

    /// <summary>
    /// Объединяет списки поставленных пинов сервиса за два шага: при повторной установке пина
    /// на тот же список маршрута оставляет последний <c>Applied</c> (который сейчас в <c>hosts</c>),
    /// но сохраняет самое первое <c>Previous</c> до начала сессии.
    /// </summary>
    public static IReadOnlyList<AppliedServicePin> MergePins(
        IReadOnlyList<AppliedServicePin> first,
        IReadOnlyList<AppliedServicePin> second)
    {
        if (first.Count == 0)
            return second;
        if (second.Count == 0)
            return first;

        var merged = new List<AppliedServicePin>(first.Count + second.Count);
        merged.AddRange(first);

        foreach (var pin in second)
        {
            int idx = merged.FindIndex(existing =>
                (existing.Applied.Match == pin.Applied.Match
                    && existing.Applied.Matches(pin.Applied.Value))
                || string.Equals(existing.SolutionId, pin.SolutionId, StringComparison.OrdinalIgnoreCase));

            if (idx >= 0)
                merged[idx] = pin with { Previous = merged[idx].Previous };
            else
                merged.Add(pin);
        }

        return merged;
    }

    /// <summary>Объединяет ранее сохранённые и вновь поставленные ID пинов сервиса без дублей.</summary>
    public static IReadOnlyList<string> MergePinIds(
        IReadOnlyList<string>? existing,
        IReadOnlyList<AppliedServicePin> added)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (existing is not null)
        {
            foreach (var id in existing)
            {
                if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
                    result.Add(id);
            }
        }

        foreach (var pin in added)
        {
            if (!string.IsNullOrWhiteSpace(pin.SolutionId) && seen.Add(pin.SolutionId))
                result.Add(pin.SolutionId);
        }

        return result;
    }

    private sealed class AddressNameComparer : IEqualityComparer<(string Address, string Name)>
    {
        public static AddressNameComparer Instance { get; } = new();

        public bool Equals((string Address, string Name) x, (string Address, string Name) y) =>
            string.Equals(x.Address, y.Address, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Address, string Name) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Address),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
