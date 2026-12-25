using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.ModApi;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Mods;

/// <summary>
/// Реализация <see cref="IModProxyTools"/> со стороны хоста: единый парсер,
/// временный пробник <c>sing-box</c> и изолированные локальные подписки мода.
/// </summary>
internal sealed class ModProxyToolsHost : IModProxyTools
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly RuleSet MinimalValidationRules = new()
    {
        Operating = OperatingMode.Selective,
        DefaultMode = RoutingMode.Direct,
        Rules = [],
    };

    private readonly string _modId;
    private readonly string _dataDirectory;
    private readonly Action<string> _log;
    private readonly Action _raiseChanged;
    private readonly string? _subscriptionsDirectory;
    private readonly string? _bookPath;
    private readonly Func<string?> _findSingBox;
    private readonly Func<IReadOnlyList<ProxyServer>, ProbeOptions, Action<ProbeResult>?, CancellationToken, Task<IReadOnlyList<ProbeResult>>>? _probeOverride;
    private readonly Func<string, CancellationToken, Task<(bool Ok, string? Error)>>? _checkOverride;
    private readonly object _ownedLock = new();

    public ModProxyToolsHost(
        string modId,
        string dataDirectory,
        Action<string> log,
        Action raiseChanged,
        string? subscriptionsDirectory = null,
        string? bookPath = null,
        Func<string?>? findSingBox = null,
        Func<IReadOnlyList<ProxyServer>, ProbeOptions, Action<ProbeResult>?, CancellationToken, Task<IReadOnlyList<ProbeResult>>>? probeOverride = null,
        Func<string, CancellationToken, Task<(bool Ok, string? Error)>>? checkOverride = null)
    {
        _modId = modId;
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _log = log;
        _raiseChanged = raiseChanged;
        _subscriptionsDirectory = subscriptionsDirectory;
        _bookPath = bookPath;
        _findSingBox = findSingBox ?? (() => SingBoxExecutable.Find());
        _probeOverride = probeOverride;
        _checkOverride = checkOverride;
    }

    public bool IsProbeAvailable => _probeOverride is not null || _findSingBox() is { Length: > 0 } p && File.Exists(p);

    public ModProxyParseResult ParseContent(string content, bool deduplicate = true)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new ModProxyParseResult([], 0, []);

        var (entries, errors) = SubscriptionParser.ParseBodyWithRaw(content);
        var seen = deduplicate ? new HashSet<string>(StringComparer.Ordinal) : null;
        var candidates = new List<ModProxyCandidate>(entries.Count);
        var keptServers = new List<ProxyServer>(entries.Count);

        foreach (var entry in entries)
        {
            var server = entry.Server;
            var identity = SubscriptionPool.IdentityHash(server);
            if (seen is not null && !seen.Add(identity))
                continue;

            bool isUri = !string.IsNullOrWhiteSpace(entry.OriginalUri);
            string payload;
            bool usable = server.IsUsableOutbound;
            string? unusableReason = server.Unusable;

            if (isUri)
            {
                payload = entry.OriginalUri!;
            }
            else
            {
                var serialized = SingBoxConfigCompiler.BuildSingleOutboundJson(server);
                if (string.IsNullOrEmpty(serialized))
                {
                    payload = string.Empty;
                    usable = false;
                    unusableReason ??= "узел без URI не сериализуется в исходящий sing-box";
                }
                else
                {
                    payload = serialized;
                }
            }

            keptServers.Add(server);
            candidates.Add(new ModProxyCandidate
            {
                RawPayload = payload,
                IsUri = isUri,
                Identity = identity,
                Tag = server.Tag,
                Protocol = server.Protocol.ToString().ToLowerInvariant(),
                Security = server.Security.ToLowerInvariant(),
                Transport = server.Transport.ToLowerInvariant(),
                Host = server.Host,
                Port = server.Port,
                IsUsable = usable,
                UnusableReason = unusableReason,
                RealityMlkemHint = server.RealityMlkemHint,
            });
        }

        var unknownKeys = SubscriptionDigest.UnknownQueryKeys(keptServers)
            .Take(16)
            .Select(kv => kv.Key)
            .ToList();

        return new ModProxyParseResult(candidates, errors.Count, unknownKeys);
    }

    public IReadOnlyList<string> ExtractLinks(string text) => ProxyUriParser.ExtractLinks(text);

    public string ReplaceFragment(string uri, string? newTag) => ProxyUriParser.ReplaceFragment(uri, newTag);

    public async Task<IReadOnlyList<ModProxyProbeItemResult>> ProbeManyAsync(
        IReadOnlyList<ModProxyCandidate> candidates,
        ModProxyProbeOptions options,
        Action<ModProxyProbeItemResult>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (candidates is null || candidates.Count == 0)
            return [];

        options ??= new ModProxyProbeOptions();
        var results = new List<ModProxyProbeItemResult>(candidates.Count);
        var toProbe = new List<(ProxyServer Server, ModProxyCandidate Candidate, string InternalTag)>(candidates.Count);
        var byTag = new Dictionary<string, ModProxyCandidate>(candidates.Count, StringComparer.Ordinal);

        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (!candidate.IsUsable || !TryReconstructServer(candidate, out var server) || server is null || !server.IsUsableOutbound)
            {
                var failed = new ModProxyProbeItemResult
                {
                    Candidate = candidate,
                    Alive = false,
                    Error = candidate.UnusableReason ?? "сервер не пригоден для sing-box",
                };
                results.Add(failed);
                onProgress?.Invoke(failed);
                continue;
            }

            var internalTag = $"modp-{i}";
            var taggedServer = server with { Tag = internalTag };
            toProbe.Add((taggedServer, candidate, internalTag));
            byTag[internalTag] = candidate;
        }

        if (toProbe.Count == 0)
            return results;

        var singBox = _probeOverride is null ? _findSingBox() : null;
        if (_probeOverride is null && (string.IsNullOrWhiteSpace(singBox) || !File.Exists(singBox)))
        {
            foreach (var (_, candidate, _) in toProbe)
            {
                var missing = new ModProxyProbeItemResult
                {
                    Candidate = candidate,
                    Alive = false,
                    Error = "sing-box.exe не найден рядом с NetZapret",
                };
                results.Add(missing);
                onProgress?.Invoke(missing);
            }

            return results;
        }

        int maxPar = options.UseBatchEngine ? 32 : 12;
        int parallelism = Math.Clamp(options.MaxParallelism, 1, maxPar);
        int requestMs = Math.Clamp(options.RequestTimeoutMs, 1000, 10_000);
        int totalMs = Math.Clamp(options.TotalTimeoutMs, 2000, 20_000);
        int verifyPayloadBytes = options.VerifyPayloadBytes > 0
            ? Math.Clamp(options.VerifyPayloadBytes, 65_536, 2_097_152)
            : 0;
        if ((options.MeasureSpeed || verifyPayloadBytes > 0) && totalMs < 12_000)
            totalMs = 12_000;

        IReadOnlyList<string> urls = !string.IsNullOrWhiteSpace(options.ConnectivityUrl)
            && Uri.TryCreate(options.ConnectivityUrl.Trim(), UriKind.Absolute, out var customUri)
            && (customUri.Scheme == Uri.UriSchemeHttp || customUri.Scheme == Uri.UriSchemeHttps)
                ? [customUri.ToString()]
                : [Ping.Cloudflare, Ping.Google, Ping.Microsoft];

        var workDir = Path.Combine(
            Path.GetTempPath(),
            "netzapret-mod-probe",
            SanitizeSegment(_modId),
            Guid.NewGuid().ToString("N")[..8]);

        var probeOptions = new ProbeOptions
        {
            ListenPort = 0,
            Parallelism = parallelism,
            RequestTimeout = TimeSpan.FromMilliseconds(requestMs),
            TotalTimeout = TimeSpan.FromMilliseconds(totalMs),
            WorkDirectory = workDir,
            KeepArtifacts = false,
            LogLevel = "warn",
            ConnectivityUrls = urls,
            RealityMlkemAuto = true,
            DetectCountry = options.DetectCountry,
            MeasureSpeed = options.MeasureSpeed,
            SpeedTestBytes = Math.Clamp(options.SpeedTestBytes, 65_536, 2_097_152),
            VerifyPayloadBytes = verifyPayloadBytes,
            TcpPrecheck = options.TcpPrecheck,
            TcpPrecheckTimeoutMs = 1100,
            BatchSize = 100,
        };

        var sync = new object();

        void HandleOne(ProbeResult probeResult)
        {
            if (!byTag.TryGetValue(probeResult.ServerTag, out var candidate))
                return;

            var item = new ModProxyProbeItemResult
            {
                Candidate = candidate,
                Alive = probeResult.Success,
                LatencyMs = probeResult.Latency is { } lat ? Math.Max(1, (int)Math.Round(lat.TotalMilliseconds)) : null,
                DownloadMbps = probeResult.DownloadMbps,
                CountryCode = probeResult.CountryCode,
                Error = probeResult.Success ? null : LogSecrets.Scrub(probeResult.Error ?? "сервер не ответил"),
                RealityMlkemUsed = probeResult.RealityMlkemUsed,
            };

            lock (sync)
                results.Add(item);

            try { onProgress?.Invoke(item); } catch { }
        }

        try
        {
            var serversToProbe = toProbe.Select(x => x.Server).ToList();
            if (_probeOverride is not null)
            {
                await _probeOverride(serversToProbe, probeOptions, HandleOne, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var probe = new ProxyProbe(singBox!);
                if (options.UseBatchEngine)
                    await probe.RunManyBatchAsync(serversToProbe, probeOptions, HandleOne, cancellationToken).ConfigureAwait(false);
                else
                    await probe.RunManyAsync(serversToProbe, probeOptions, HandleOne, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                    Directory.Delete(workDir, recursive: true);
            }
            catch
            {
            }
        }

        return results;
    }

    public async Task<ModValidatedSubscriptionBody> BuildValidatedSubscriptionBodyAsync(
        IReadOnlyList<(ModProxyCandidate Candidate, string Tag)> items,
        CancellationToken cancellationToken = default)
    {
        if (items is null || items.Count == 0)
            return new ModValidatedSubscriptionBody(string.Empty, 0, 0);

        var prepared = new List<(ProxyServer Server, ModProxyCandidate Candidate, string Tag)>(items.Count);
        int skippedInvalid = 0;

        foreach (var (candidate, rawTag) in items)
        {
            var tag = string.IsNullOrWhiteSpace(rawTag) ? candidate.Tag : rawTag.Trim();
            if (!TryReconstructServer(candidate, out var server) || server is null || !server.IsUsableOutbound)
            {
                skippedInvalid++;
                continue;
            }

            prepared.Add((server with { Tag = tag }, candidate, tag));
        }

        if (prepared.Count == 0)
            return new ModValidatedSubscriptionBody(string.Empty, 0, skippedInvalid);

        var serverToEntry = new Dictionary<ProxyServer, (ModProxyCandidate Candidate, string Tag)>(prepared.Count);
        var serverList = new List<ProxyServer>(prepared.Count);
        foreach (var item in prepared)
        {
            serverList.Add(item.Server);
            serverToEntry[item.Server] = (item.Candidate, item.Tag);
        }

        var singBox = _checkOverride is null ? _findSingBox() : null;
        var validated = await SingBoxOutboundValidator.CompileAndValidateAsync(
            new SingBoxConfigCompiler(),
            MinimalValidationRules,
            serverList,
            new SingBoxOptions { UseTun = false },
            singBox,
            cancellationToken,
            checker: _checkOverride).ConfigureAwait(false);

        var validEntries = new List<(ProxyServer Server, ModProxyCandidate Candidate, string Tag)>(validated.Compilation.UsedServers.Count);
        foreach (var used in validated.Compilation.UsedServers)
        {
            if (serverToEntry.TryGetValue(used, out var info))
                validEntries.Add((used, info.Candidate, info.Tag));
        }

        int rejected = skippedInvalid + validated.Rejected.Count + validated.Compilation.SkippedServers.Count;
        if (validEntries.Count == 0)
            return new ModValidatedSubscriptionBody(string.Empty, 0, rejected);

        bool allUri = validEntries.All(e => e.Candidate.IsUri && !string.IsNullOrWhiteSpace(e.Candidate.RawPayload));
        string body;
        if (allUri)
        {
            var sb = new StringBuilder(validEntries.Count * 160);
            foreach (var (_, candidate, tag) in validEntries)
                sb.AppendLine(ProxyUriParser.ReplaceFragment(candidate.RawPayload, tag));
            body = sb.ToString().TrimEnd();
        }
        else
        {
            var nonEndpoint = validEntries
                .Where(e => !e.Server.IsEndpoint)
                .Select(e => (e.Server, e.Tag))
                .ToList();
            body = SingBoxConfigCompiler.BuildOutboundsDocument(nonEndpoint);
        }

        return new ModValidatedSubscriptionBody(body, validEntries.Count, rejected);
    }

    public ModSubscriptionInfo GetOwnSubscription(string slot = "default")
    {
        var cleanSlot = NormalizeSlot(slot);
        var owned = LoadOwnedMap();

        if (!owned.TryGetValue(cleanSlot, out var localUrl) || !LocalSubscriptions.IsLocal(localUrl))
            return new ModSubscriptionInfo(false, null, string.Empty, false, 0, null);

        var book = LoadBook();
        var entry = book.Entries.FirstOrDefault(e => SubscriptionBook.Same(e.Url, localUrl));
        var read = LocalSubscriptions.Read(localUrl, _subscriptionsDirectory);

        if (entry is null && read is null)
            return new ModSubscriptionInfo(false, null, string.Empty, false, 0, null);

        return new ModSubscriptionInfo(
            Exists: entry is not null && read is not null,
            LocalUrl: localUrl,
            Name: entry?.Name ?? string.Empty,
            InPool: entry?.Working == true,
            ServerCount: read?.Info.Servers.Count ?? 0,
            UpdatedAt: read?.At);
    }

    public IReadOnlyList<ModProxyCandidate> ReadOwnSubscription(string slot = "default")
    {
        var cleanSlot = NormalizeSlot(slot);
        var owned = LoadOwnedMap();

        if (!owned.TryGetValue(cleanSlot, out var localUrl) || !LocalSubscriptions.IsLocal(localUrl))
            return [];

        var filePath = LocalSubscriptions.FilePath(localUrl, _subscriptionsDirectory);
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return [];

        try
        {
            var body = File.ReadAllText(filePath, Encoding.UTF8);
            return ParseContent(body, deduplicate: true).Candidates;
        }
        catch
        {
            return [];
        }
    }

    public ModSubscriptionWriteResult SaveOwnSubscription(
        string name,
        string body,
        bool enableInPool,
        string slot = "default")
    {
        var cleanSlot = NormalizeSlot(slot);
        var cleanName = string.IsNullOrWhiteSpace(name) ? $"Мод {_modId}" : name.Trim();
        if (cleanName.Length > 64)
            cleanName = cleanName[..64];

        if (string.IsNullOrWhiteSpace(body))
            return new ModSubscriptionWriteResult(false, "Список серверов пуст — сохранять нечего.", 0, GetOwnSubscription(cleanSlot));

        if (Encoding.UTF8.GetByteCount(body) > LocalSubscriptions.MaxFileBytes)
            return new ModSubscriptionWriteResult(false, "Размер списка превышает допустимый лимит (5 МБ).", 0, GetOwnSubscription(cleanSlot));

        var (servers, _) = SubscriptionParser.ParseBody(body);
        if (servers.Count == 0)
            return new ModSubscriptionWriteResult(false, "В подготовленном списке не нашлось ни одного рабочего сервера.", 0, GetOwnSubscription(cleanSlot));

        lock (_ownedLock)
        {
            var owned = LoadOwnedMap();
            string localUrl;
            if (owned.TryGetValue(cleanSlot, out var existingUrl)
                && LocalSubscriptions.IsLocal(existingUrl)
                && LocalSubscriptions.Replace(existingUrl, body, _subscriptionsDirectory))
            {
                localUrl = existingUrl;
            }
            else
            {
                localUrl = LocalSubscriptions.Save(body, _subscriptionsDirectory);
                owned[cleanSlot] = localUrl;
                SaveOwnedMap(owned);
            }

            var book = LoadBook();
            var existingEntry = book.Entries.FirstOrDefault(e => SubscriptionBook.Same(e.Url, localUrl));
            if (existingEntry is not null)
            {
                existingEntry.Name = cleanName;
                existingEntry.InPool = enableInPool;
            }
            else
            {
                book.Entries.Add(new SubscriptionEntry
                {
                    Name = cleanName,
                    Url = localUrl,
                    Open = true,
                    InPool = enableInPool,
                });
            }

            book.Save(_bookPath);

            // В боевом режиме синхронизируем указатель AppSettings.SubscriptionUrl через штатный SetWorking.
            if (_bookPath is null)
                SubscriptionBook.SetWorking(localUrl, enableInPool);

            _log($"мод «{_modId}» обновил локальную подписку «{cleanName}»: серверов {servers.Count}, в пуле={(enableInPool ? "да" : "нет")}");
            _raiseChanged();

            var info = GetOwnSubscription(cleanSlot);
            return new ModSubscriptionWriteResult(
                true,
                $"Сохранено серверов: {servers.Count} («{cleanName}»).",
                servers.Count,
                info);
        }
    }

    public bool RemoveOwnSubscription(string slot = "default")
    {
        var cleanSlot = NormalizeSlot(slot);

        lock (_ownedLock)
        {
            var owned = LoadOwnedMap();
            if (!owned.TryGetValue(cleanSlot, out var localUrl) || !LocalSubscriptions.IsLocal(localUrl))
                return false;

            owned.Remove(cleanSlot);
            SaveOwnedMap(owned);

            var book = LoadBook();
            bool removedFromBook = book.Entries.RemoveAll(e => SubscriptionBook.Same(e.Url, localUrl)) > 0;
            if (removedFromBook)
            {
                book.Save(_bookPath);
                if (_bookPath is null)
                    SubscriptionBook.SetWorking(localUrl, false);
            }

            var filePath = LocalSubscriptions.FilePath(localUrl, _subscriptionsDirectory);
            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                try { File.Delete(filePath); } catch { }
            }

            _log($"мод «{_modId}» удалил собственную локальную подписку (слот «{cleanSlot}»)");
            _raiseChanged();
            return true;
        }
    }

    public ModIcon? GetCountryFlagIcon(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
            return null;

        var code = countryCode.Trim();
        if (code.Length != 2)
            return null;

        var bmp = FlagImages.For(code);
        return bmp is not null ? ModIcon.FromImageSource(bmp) : null;
    }

    private static bool TryReconstructServer(ModProxyCandidate candidate, out ProxyServer? server)
    {
        server = null;
        if (string.IsNullOrWhiteSpace(candidate.RawPayload))
            return false;

        if (candidate.IsUri)
            return ProxyUriParser.TryParse(candidate.RawPayload, out server, out _);

        var (servers, _) = SubscriptionParser.ParseBody("{\"outbounds\":[" + candidate.RawPayload + "]}");
        if (servers.Count == 0)
            return false;

        server = servers[0];
        return true;
    }

    private SubscriptionBook LoadBook() =>
        SubscriptionBook.Load(_bookPath, mergeSettingsUrl: _bookPath is null);

    private string OwnedMapPath => Path.Combine(_dataDirectory, "owned-subscriptions.json");

    private Dictionary<string, string> LoadOwnedMap()
    {
        try
        {
            if (!File.Exists(OwnedMapPath))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var json = File.ReadAllText(OwnedMapPath, Encoding.UTF8);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);
            return map is not null
                ? new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveOwnedMap(Dictionary<string, string> map)
    {
        Directory.CreateDirectory(_dataDirectory);
        AtomicFile.WriteAllText(OwnedMapPath, JsonSerializer.Serialize(map, JsonOptions));
    }

    private static string NormalizeSlot(string? slot)
    {
        var raw = string.IsNullOrWhiteSpace(slot) ? "default" : slot.Trim().ToLowerInvariant();
        var sb = new StringBuilder(Math.Min(raw.Length, 32));
        foreach (char c in raw)
        {
            if (sb.Length >= 32)
                break;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                sb.Append(c);
        }

        return sb.Length > 0 ? sb.ToString() : "default";
    }

    private static string SanitizeSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return sb.Length > 0 ? sb.ToString() : "mod";
    }
}
