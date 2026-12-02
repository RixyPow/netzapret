using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace NetZapret.Linux;

[SupportedOSPlatform("linux")]
internal static class LinuxService
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const string RoutingPlanFile = "routing-plan.json";
    private const string CaptureReadyFile = "nfqws2.pid";

    public static async Task RunAsync(ServicePlan plan, string state, CancellationToken token)
    {
        using var stateLock = OpenState(state);
        var nft = new NftLease(state);
        await CleanupCoreAsync(state, nft);

        var routing = plan.Tunnel?.ReadRouting();
        var route = routing is null ? null : Lease(state, routing);
        var guard = TunnelGuard.Lease(state);
        if (routing is not null && plan.Capture?.OutputInterface == routing.Interface)
            throw new ArgumentException("Интерфейс NFQUEUE должен отличаться от TUN.");

        int? dnsLink = null;
        LinuxProcess? tunnel = null;
        LinuxProcess? desync = null;

        try
        {
            if (plan.StrictTunnel)
            {
                TunnelGuard.CheckSocketMark(plan.Tunnel!.ConfigFile);
                await guard.EnsureAppliedAsync(key => TunnelGuard.BuildBatch(routing!.Interface, key), token);
            }
            else
            {
                await guard.CleanupAsync(token);
            }

            if (plan.Capture is { } capture)
            {
                capture.BuildBatch(Guid.Empty);
                await Command.RunAsync("ip", ["link", "show", "dev", capture.OutputInterface], token);
                await nft.EnsureFreeAsync(token);
            }

            if (plan.Tunnel is { } tunnelConfig)
                await Command.RunAsync(tunnelConfig.Executable, ["check", "-c", tunnelConfig.ConfigFile], token,
                    workingDirectory: Path.GetDirectoryName(tunnelConfig.ConfigFile));

            if (plan.ManageSystemDns)
            {
                TunnelDns.CheckProfile(plan.Tunnel!.ConfigFile);
                await TunnelDns.CheckAvailabilityAsync(token);
            }

            if (plan.Capture is { } capturePlan)
            {
                var readyFile = Path.Combine(state, CaptureReadyFile);
                File.Delete(readyFile);
                desync = LinuxProcess.Start(capturePlan.Executable, capturePlan.EngineArguments(readyFile),
                    Path.GetDirectoryName(capturePlan.Executable));
                // Zapret 2 writes its own PID after nfq_init has claimed and configured the queue.
                await WaitForStartupAsync(desync, "nfqws2", ct => OwnsQueueAsync(desync.Id, readyFile, ct), token);
            }

            if (route is not null && plan.Tunnel is { } tunnelPlan)
            {
                await route.EnsureFreeAsync(token);
                SaveRoutingPlan(state, routing!);
                tunnel = LinuxProcess.Start(tunnelPlan.Executable, ["run", "-c", tunnelPlan.ConfigFile],
                    Path.GetDirectoryName(tunnelPlan.ConfigFile));
                await WaitForRoutingAsync(tunnel, routing!, token);
                await route.RecordAsync(token);
                if (plan.ManageSystemDns)
                {
                    await TunnelDns.CheckAvailabilityAsync(token);
                    dnsLink = await route.OwnedInterfaceIndexAsync(token)
                        ?? throw new IOException("Интерфейс TUN исчез до подключения системного DNS.");
                    await TunnelDns.ConfigureAsync(dnsLink.Value, token);
                }
            }

            if (desync is not null && plan.Capture is { } capturePlanToApply)
            {
                if (desync.HasExited)
                    throw new IOException($"nfqws2 завершился при старте с кодом {await desync.WaitAsync(token)}.");

                await nft.ApplyAsync(capturePlanToApply, token);
            }

            token.ThrowIfCancellationRequested();
            if (tunnel?.HasExited == true || desync?.HasExited == true)
                await WatchAsync(tunnel, desync, token);

            await SystemdNotify.ReadyAsync(Environment.GetEnvironmentVariable("NOTIFY_SOCKET"),
                tunnel is not null && !plan.ClassifierOnly, desync is not null, token);
            Console.WriteLine($"NetZapret ready (sing-box PID {tunnel?.Id.ToString() ?? "-"}, nfqws2 PID {desync?.Id.ToString() ?? "-"}).");

            await WatchAsync(tunnel, desync, token);
        }
        finally
        {
            // Stop sending packets to the queue before its consumer releases it.
            // CleanupCoreAsync retries so a failed detach is reported with the final state.
            try { await nft.CleanupAsync(CancellationToken.None); }
            catch (Exception error) { Console.Error.WriteLine($"Отключение NFQUEUE: {error.Message}"); }

            if (dnsLink is { } index)
            {
                try
                {
                    if (await route!.OwnedInterfaceIndexAsync(CancellationToken.None) == index)
                        await TunnelDns.RevertAsync(index, CancellationToken.None);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"Системный DNS: {error.Message}");
                }
            }

            // sing-box's native shutdown can remove overlapping foreign policy rules.
            // Stop it without that teardown and use only the journal-based cleanup below.
            await Task.WhenAll(DisposeAsync(tunnel, force: true), DisposeAsync(desync, force: false));

            // A caught startup interruption can still leave partial engine state.
            // Snapshot after the child has stopped changing policy routing.
            if (tunnel is not null && route is { HasJournal: false })
            {
                try { await route.RecordAsync(CancellationToken.None); }
                catch (Exception error) { Console.Error.WriteLine($"Снимок при остановке: {error.Message}"); }
            }

            await CleanupCoreAsync(state, nft);
            if (plan.StrictTunnel && token.IsCancellationRequested)
                await guard.CleanupAsync(CancellationToken.None);
        }
    }

    public static async Task UnlockAsync(string state)
    {
        using var stateLock = OpenState(state);
        await TunnelGuard.Lease(state).CleanupAsync(CancellationToken.None);
    }

    public static async Task CleanupAsync(string state)
    {
        using var stateLock = OpenState(state);
        await CleanupCoreAsync(state, new NftLease(state));
    }

    private static async Task CleanupCoreAsync(string state, NftLease nft)
    {
        Exception? nftError = null;

        try { await nft.CleanupAsync(CancellationToken.None); }
        catch (Exception error) { nftError = error; }

        try
        {
            var descriptor = Path.Combine(state, RoutingPlanFile);
            if (File.Exists(descriptor))
            {
                var routing = JsonSerializer.Deserialize<TunnelRouting>(File.ReadAllText(descriptor))
                    ?? throw new IOException("Не удалось прочитать сохранённые параметры TUN.");
                var lease = Lease(state, routing);

                if (lease.HasJournal)
                    await lease.CleanupAsync(CancellationToken.None);
                else
                    await lease.EnsureFreeAsync(CancellationToken.None);

                File.Delete(descriptor);
            }
        }
        catch (Exception error) when (nftError is not null)
        {
            throw new InvalidOperationException($"{nftError.Message}{Environment.NewLine}{error.Message}", error);
        }

        if (nftError is not null)
            throw new InvalidOperationException(nftError.Message, nftError);

        File.Delete(Path.Combine(state, CaptureReadyFile));
    }

    private static void SaveRoutingPlan(string state, TunnelRouting routing)
    {
        // Save the routing coordinates before the engine can change the network.
        var path = Path.Combine(state, RoutingPlanFile);
        var temporary = path + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(routing));
        File.Move(temporary, path);
    }

    private static FileStream OpenState(string state)
    {
        if (!Path.IsPathFullyQualified(state))
            throw new ArgumentException("Каталог состояния должен быть задан абсолютным путём.");

        Directory.CreateDirectory(state, PrivateDirectory);
        if ((File.GetAttributes(state) & FileAttributes.ReparsePoint) != 0
            || (File.GetUnixFileMode(state) & ~PrivateDirectory) != 0)
            throw new IOException("Каталог состояния должен быть обычным каталогом с правами 0700.");

        return new FileStream(Path.Combine(state, "service.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static RouteLease Lease(string state, TunnelRouting routing) =>
        new(state, routing.Interface, routing.TableIndex, routing.RuleIndex);

    private static Task WaitForRoutingAsync(LinuxProcess process, TunnelRouting routing, CancellationToken token)
    {
        var priority = (routing.RuleIndex + 10).ToString(CultureInfo.InvariantCulture) + ":";

        return WaitForStartupAsync(process, "sing-box", async ct =>
            await ReadyAsync("-4", ct) && (!routing.Ipv6 || await ReadyAsync("-6", ct)), token);

        async Task<bool> ReadyAsync(string family, CancellationToken ct)
        {
            var rules = await Command.RunAsync("ip", [family, "-o", "rule", "show"], ct);
            return rules.Split('\n').Any(line =>
                line.StartsWith(priority, StringComparison.Ordinal) && line.TrimEnd().EndsWith(" nop", StringComparison.Ordinal));
        }
    }

    private static async Task<bool> OwnsQueueAsync(int pid, string readyFile, CancellationToken token)
    {
        try
        {
            var contents = await File.ReadAllTextAsync(readyFile, token);
            return contents.Trim() == pid.ToString(CultureInfo.InvariantCulture);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static async Task WaitForStartupAsync(LinuxProcess process, string name,
        Func<CancellationToken, Task<bool>> ready, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));

        try
        {
            while (!process.HasExited)
            {
                if (await ready(deadline.Token) && !process.HasExited)
                    return;

                await Task.Delay(100, deadline.Token);
            }

            throw new IOException($"{name} завершился при старте с кодом {await process.WaitAsync(token)}.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"{name} не подтвердил готовность за 8 секунд.");
        }
    }

    private static async Task WatchAsync(LinuxProcess? tunnel, LinuxProcess? desync, CancellationToken token)
    {
        var exits = new List<Task<int>>(2);
        var tunnelExit = tunnel?.WaitAsync(token);
        if (tunnelExit is not null) exits.Add(tunnelExit);
        if (desync is not null) exits.Add(desync.WaitAsync(token));

        var finished = await Task.WhenAny(exits);
        var exit = await finished;
        token.ThrowIfCancellationRequested();

        var name = finished == tunnelExit ? "sing-box" : "nfqws2";
        throw new IOException($"{name} завершился с кодом {exit}.");
    }

    private static async Task DisposeAsync(LinuxProcess? engine, bool force)
    {
        if (engine is null)
            return;

        try
        {
            if (force)
                await engine.StopImmediatelyAsync();
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }
}
