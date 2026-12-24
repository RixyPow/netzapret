using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using NetZapret.Core.Rules;
using NetZapret.Subscriptions;

namespace NetZapret.Proxy;

/// <summary>Исходящий сервер, отклонённый проверкой <c>sing-box check</c>.</summary>
public sealed record RejectedOutbound(ProxyServer Server, string Reason);

/// <summary>Итог сборки конфига sing-box с защитной проверкой <c>sing-box check</c>.</summary>
public sealed record ValidatedCompilation(
    CompilationResult Compilation,
    IReadOnlyList<RejectedOutbound> Rejected,
    int CheckCalls,
    bool CheckSkipped);

/// <summary>
/// Проверяет собранный конфиг через <c>sing-box check</c> и при сбое
/// изолирует битые исходящие (сперва по индексу/тегу из stderr, затем
/// дихотомией с бюджетом проверок), чтобы один сломанный сервер не ронял
/// весь туннель.
/// </summary>
public static class SingBoxOutboundValidator
{
    public const int DefaultMaxChecks = 24;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex OutboundIndexPattern = new(
        @"\boutbounds\[(\d+)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex EndpointIndexPattern = new(
        @"\bendpoints\[(\d+)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex TaggedErrorPattern = new(
        @"\b(?:outbound|endpoint)/[a-zA-Z0-9_-]+\[([^\]]+)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex UuidPattern = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex QuotedSecretPattern = new(
        @"((?:password|uuid|private_key|public_key|pre_shared_key|auth_str|secret|token)""?\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s,}\]]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>
    /// Собирает конфиг и проверяет его через <c>sing-box check</c> (или переданный <paramref name="checker"/>).
    /// Если движок не найден (<paramref name="singBoxPath"/> отсутствует и <paramref name="checker"/> не задан),
    /// возвращает обычную сборку с <see cref="ValidatedCompilation.CheckSkipped"/> = <c>true</c>.
    /// </summary>
    public static async Task<ValidatedCompilation> CompileAndValidateAsync(
        SingBoxConfigCompiler compiler,
        RuleSet ruleSet,
        IReadOnlyList<ProxyServer> servers,
        SingBoxOptions options,
        string? singBoxPath,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<(bool Ok, string? Error)>>? checker = null,
        int maxChecks = DefaultMaxChecks)
    {
        var initial = compiler.Compile(ruleSet, servers, options);

        if (initial.UsedServers.Count == 0)
            return new ValidatedCompilation(initial, [], 0, CheckSkipped: true);

        Func<string, CancellationToken, Task<(bool Ok, string? Error)>>? runCheck = checker;
        if (runCheck is null)
        {
            if (string.IsNullOrWhiteSpace(singBoxPath) || !File.Exists(singBoxPath))
                return new ValidatedCompilation(initial, [], 0, CheckSkipped: true);

            runCheck = (json, ct) => RunSingBoxCheckAsync(singBoxPath, json, ct);
        }

        int budget = Math.Max(1, maxChecks);
        int checkCalls = 0;

        async Task<(bool Ok, string? Error)> CheckAsync(string json)
        {
            checkCalls++;
            return await runCheck(json, cancellationToken).ConfigureAwait(false);
        }

        var (ok, error) = await CheckAsync(initial.Json).ConfigureAwait(false);
        if (ok)
            return new ValidatedCompilation(initial, [], checkCalls, CheckSkipped: false);

        var candidates = initial.UsedServers.ToList();
        var rejected = new List<RejectedOutbound>();
        var currentCompilation = initial;
        var currentError = error;

        // Быстрый путь (до 3 шагов): если sing-box прямо назвал виновный outbound[N] / [tag],
        // убираем его без дихотомии — на 1 битый сервер уходит ровно 2 запуска check.
        for (int fast = 0; fast < 3 && candidates.Count > 0 && checkCalls < budget; fast++)
        {
            var culprit = TryFindCulprit(currentCompilation, currentError);
            if (culprit is null || !candidates.Remove(culprit))
                break;

            rejected.Add(new RejectedOutbound(culprit, SanitizeError(currentError)));

            if (candidates.Count == 0)
            {
                var emptyRes = compiler.Compile(ruleSet, [], options) with { SkippedServers = initial.SkippedServers };
                return new ValidatedCompilation(emptyRes, rejected, checkCalls, CheckSkipped: false);
            }

            currentCompilation = compiler.Compile(ruleSet, candidates, options) with { SkippedServers = initial.SkippedServers };
            var next = await CheckAsync(currentCompilation.Json).ConfigureAwait(false);
            if (next.Ok)
                return new ValidatedCompilation(currentCompilation, rejected, checkCalls, CheckSkipped: false);

            currentError = next.Error;
        }

        if (candidates.Count == 0)
        {
            var emptyRes = compiler.Compile(ruleSet, [], options) with { SkippedServers = initial.SkippedServers };
            return new ValidatedCompilation(emptyRes, rejected, checkCalls, CheckSkipped: false);
        }

        // Одиночный оставшийся сервер уже провалил проверку выше — дихотомия не нужна,
        // только проверяем, исправен ли сам каркас конфига без серверов.
        if (checkCalls < budget)
        {
            var skeleton = compiler.Compile(ruleSet, [], options);
            var skeletonCheck = await CheckAsync(skeleton.Json).ConfigureAwait(false);
            if (!skeletonCheck.Ok)
            {
                // Ошибка не в серверах (DNS/правила/общие секции) — не маскируем её выбросом серверов.
                return new ValidatedCompilation(initial, [], checkCalls, CheckSkipped: false);
            }
        }

        if (candidates.Count == 1)
        {
            rejected.Add(new RejectedOutbound(candidates[0], SanitizeError(currentError)));
            var emptyRes = compiler.Compile(ruleSet, [], options) with { SkippedServers = initial.SkippedServers };
            return new ValidatedCompilation(emptyRes, rejected, checkCalls, CheckSkipped: false);
        }

        // Дихотомия: делим список пополам; чистая половина принимается за 1 проверку.
        var good = await FilterByDichotomyAsync(
            candidates,
            batch => compiler.Compile(ruleSet, batch, options).Json,
            CheckAsync,
            () => checkCalls < budget,
            rejected).ConfigureAwait(false);

        var finalCompilation = compiler.Compile(ruleSet, good, options) with { SkippedServers = initial.SkippedServers };
        return new ValidatedCompilation(finalCompilation, rejected, checkCalls, CheckSkipped: false);
    }

    private static async Task<List<ProxyServer>> FilterByDichotomyAsync(
        List<ProxyServer> batch,
        Func<IReadOnlyList<ProxyServer>, string> compileBatch,
        Func<string, Task<(bool Ok, string? Error)>> checkAsync,
        Func<bool> hasBudget,
        List<RejectedOutbound> rejected)
    {
        if (batch.Count == 0 || !hasBudget())
            return [];

        if (batch.Count == 1)
        {
            var single = await checkAsync(compileBatch(batch)).ConfigureAwait(false);
            if (single.Ok)
                return [batch[0]];

            rejected.Add(new RejectedOutbound(batch[0], SanitizeError(single.Error)));
            return [];
        }

        int mid = batch.Count / 2;
        var left = batch.GetRange(0, mid);
        var right = batch.GetRange(mid, batch.Count - mid);

        var result = new List<ProxyServer>(batch.Count);

        if (hasBudget())
        {
            var leftCheck = await checkAsync(compileBatch(left)).ConfigureAwait(false);
            if (leftCheck.Ok)
                result.AddRange(left);
            else if (left.Count == 1)
                rejected.Add(new RejectedOutbound(left[0], SanitizeError(leftCheck.Error)));
            else
                result.AddRange(await FilterByDichotomyAsync(left, compileBatch, checkAsync, hasBudget, rejected).ConfigureAwait(false));
        }

        if (hasBudget())
        {
            var rightCheck = await checkAsync(compileBatch(right)).ConfigureAwait(false);
            if (rightCheck.Ok)
                result.AddRange(right);
            else if (right.Count == 1)
                rejected.Add(new RejectedOutbound(right[0], SanitizeError(rightCheck.Error)));
            else
                result.AddRange(await FilterByDichotomyAsync(right, compileBatch, checkAsync, hasBudget, rejected).ConfigureAwait(false));
        }

        return result;
    }

    /// <summary>
    /// Пытается сопоставить сообщение об ошибке <c>sing-box check</c> конкретному
    /// серверу из <see cref="CompilationResult"/> по индексу (<c>outbounds[N]</c>,
    /// <c>endpoints[M]</c>) либо по тегу (<c>outbound/vless[Tag]</c>).
    /// </summary>
    internal static ProxyServer? TryFindCulprit(CompilationResult compilation, string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return null;

        try
        {
            var tagMatch = TaggedErrorPattern.Match(error);
            if (tagMatch.Success)
            {
                var tag = tagMatch.Groups[1].Value;
                foreach (var (server, compiledTag) in compilation.ServerTags)
                {
                    if (string.Equals(compiledTag, tag, StringComparison.Ordinal))
                        return server;
                }
            }

            var outMatch = OutboundIndexPattern.Match(error);
            if (outMatch.Success
                && int.TryParse(outMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int outIdx))
            {
                // outbounds[0] всегда "direct", серверы начинаются с индекса 1.
                int serverIdx = outIdx - 1;
                if (serverIdx >= 0)
                {
                    var nonEndpoints = compilation.UsedServers.Where(s => !s.IsEndpoint).ToList();
                    if (serverIdx < nonEndpoints.Count)
                        return nonEndpoints[serverIdx];
                }
            }

            var epMatch = EndpointIndexPattern.Match(error);
            if (epMatch.Success
                && int.TryParse(epMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int epIdx))
            {
                var endpoints = compilation.UsedServers.Where(s => s.IsEndpoint).ToList();
                if (epIdx >= 0 && epIdx < endpoints.Count)
                    return endpoints[epIdx];
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return null;
    }

    /// <summary>Запускает <c>sing-box check -c temp.json</c> и удаляет временный файл с ключами в <c>finally</c>.</summary>
    public static async Task<(bool Ok, string? Error)> RunSingBoxCheckAsync(
        string singBoxPath,
        string configJson,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"netzapret-check-{Guid.NewGuid():N}.json");

        try
        {
            await File.WriteAllTextAsync(tempPath, configJson, new System.Text.UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);

            var psi = new ProcessStartInfo
            {
                FileName = singBoxPath,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("check");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(tempPath);

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("не удалось запустить sing-box check");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(CheckTimeout);

            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                if (cancellationToken.IsCancellationRequested)
                    throw;

                return (false, "sing-box check превысил таймаут");
            }

            var stderr = await stderrTask.ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);

            if (process.ExitCode == 0)
                return (true, null);

            var raw = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return (false, SanitizeError(raw, tempPath));
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
            }
        }
    }

    internal static string SanitizeError(string? raw, string? tempPath = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "sing-box check отклонил исходящий";

        var text = raw;
        if (!string.IsNullOrEmpty(tempPath))
            text = text.Replace(tempPath, "<config>", StringComparison.OrdinalIgnoreCase);

        // Берём первую содержательную строку с ошибкой (обычно FATAL[0000] decode config...).
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var chosen = lines.FirstOrDefault(l => l.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                || l.Contains("error", StringComparison.OrdinalIgnoreCase)
                || l.Contains("decode", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault()
            ?? "sing-box check отклонил исходящий";

        try
        {
            chosen = UuidPattern.Replace(chosen, "<uuid>");
            chosen = QuotedSecretPattern.Replace(chosen, "$1<скрыто>");
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return chosen.Length > 200 ? chosen[..200] + "…" : chosen;
    }
}
