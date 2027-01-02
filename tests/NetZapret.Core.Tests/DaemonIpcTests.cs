using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Ipc;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Живые интеграционные тесты IPC-протокола поверх настоящего <see cref="UnixDomainSocketEndPoint"/>
/// (работают и на Windows 10/11, и на Linux без заглушек транспорта).
/// </summary>
public sealed class DaemonIpcTests
{
    private static string NewTempSocketPath()
    {
        // Ограничение sun_path для Unix Domain Socket: 108 байт на Linux/Windows и 104 байта на macOS.
        var fileName = $"nz-{Guid.NewGuid().ToString("N")[..8]}.sock";
        var path = Path.Combine(Path.GetTempPath(), fileName);
        Assert.True(
            Encoding.UTF8.GetByteCount(path) <= 100,
            $"Временный путь сокета превышает безопасный лимит 100 байт: {path}");
        return path;
    }

    private static void TryCleanupPath(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else if (Path.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    [Fact]
    public async Task PingAsync_returns_version_pid_and_platform()
    {
        var socketPath = NewTempSocketPath();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        try
        {
            var dispatcher = new DaemonRequestDispatcher(version: "1.15.2-test");
            await using var server = new DaemonIpcServer(socketPath, dispatcher.HandleAsync);
            await server.StartAsync(cts.Token);

            Assert.True(await DaemonIpcClient.IsListeningAsync(socketPath, cts.Token));

            var client = new DaemonIpcClient(socketPath);
            var ping = await client.PingAsync(cancellationToken: cts.Token);

            Assert.Equal("1.15.2-test", ping.Version);
            Assert.Equal(Environment.ProcessId, ping.ProcessId);
            Assert.False(string.IsNullOrWhiteSpace(ping.Platform));
            Assert.Equal(DaemonProtocol.ProtocolVersion, ping.ProtocolVersion);
        }
        finally
        {
            TryCleanupPath(socketPath);
        }
    }

    [Fact]
    public async Task GetStatusAsync_reads_supervisor_state_and_settings()
    {
        var socketPath = NewTempSocketPath();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"nz-ipc-{Guid.NewGuid().ToString("N")[..8]}");
        var configDir = Path.Combine(tempRoot, "config");
        var runtimeDir = Path.Combine(tempRoot, "runtime");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        try
        {
            Directory.CreateDirectory(configDir);
            Directory.CreateDirectory(runtimeDir);

            using var scope = AppPaths.UseScope(configDirectory: configDir, runtimeDirectory: runtimeDir);

            var settings = AppSettings.Fresh with
            {
                Mode = OperatingMode.Selective,
                DesyncEnabled = true,
                TunnelEnabled = false,
                PresetName = "Universal V15 Lite",
            };
            settings.Save(AppSettings.DefaultPath);

            var dispatcher = new DaemonRequestDispatcher();
            await using var server = new DaemonIpcServer(socketPath, dispatcher.HandleAsync);
            await server.StartAsync(cts.Token);

            var client = new DaemonIpcClient(socketPath);

            // До записи supervisor.state.json движки считаются не запущенными,
            // но режим и выбранный пресет уже читаются из настроек.
            var idleStatus = await client.GetStatusAsync(cancellationToken: cts.Token);
            Assert.False(idleStatus.Running);
            Assert.Null(idleStatus.SupervisorPid);
            Assert.Equal("Universal V15 Lite", idleStatus.PresetName);
            Assert.False(string.IsNullOrWhiteSpace(idleStatus.Mode));
            Assert.Empty(idleStatus.Services);

            // Записываем состояние с текущим живым PID — IsSupervisorAlive() подтвердит его живость.
            var liveState = new SupervisorState
            {
                SupervisorProcessId = Environment.ProcessId,
                StartedAt = DateTimeOffset.Now,
                Services =
                [
                    new ServiceState
                    {
                        Name = "winws2",
                        Health = ServiceHealth.Healthy,
                        ProcessId = 4100,
                        Remark = "пресет активен",
                    },
                    new ServiceState
                    {
                        Name = "sing-box",
                        Health = ServiceHealth.Degraded,
                        ProcessId = 4200,
                        LastError = "выход подписки не отвечает",
                    },
                ],
            };
            liveState.Save(SupervisorState.DefaultPath);

            var liveStatus = await client.GetStatusAsync(cancellationToken: cts.Token);
            Assert.True(liveStatus.Running);
            Assert.Equal(Environment.ProcessId, liveStatus.SupervisorPid);
            Assert.Equal("Universal V15 Lite", liveStatus.PresetName);
            Assert.Equal(2, liveStatus.Services.Count);

            var winws = Assert.Single(liveStatus.Services, s => s.Name == "winws2");
            Assert.Equal(nameof(ServiceHealth.Healthy), winws.Health);
            Assert.Equal(4100, winws.ProcessId);
            Assert.Equal("пресет активен", winws.Remark);
            Assert.Null(winws.LastError);

            var singBox = Assert.Single(liveStatus.Services, s => s.Name == "sing-box");
            Assert.Equal(nameof(ServiceHealth.Degraded), singBox.Health);
            Assert.Equal(4200, singBox.ProcessId);
            Assert.Equal("выход подписки не отвечает", singBox.LastError);
        }
        finally
        {
            TryCleanupPath(socketPath);
            TryCleanupPath(tempRoot);
        }
    }

    [Fact]
    public async Task Unknown_method_returns_error_response()
    {
        var socketPath = NewTempSocketPath();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        try
        {
            var dispatcher = new DaemonRequestDispatcher();
            await using var server = new DaemonIpcServer(socketPath, dispatcher.HandleAsync);
            await server.StartAsync(cts.Token);

            var client = new DaemonIpcClient(socketPath);
            var response = await client.SendAsync(
                new DaemonRequest("req-42", "no_such_method"),
                cancellationToken: cts.Token);

            Assert.Equal("req-42", response.Id);
            Assert.False(response.Ok);
            Assert.Null(response.Result);
            Assert.NotNull(response.Error);
            Assert.Contains("no_such_method", response.Error, StringComparison.Ordinal);
        }
        finally
        {
            TryCleanupPath(socketPath);
        }
    }

    [Fact]
    public async Task Concurrent_clients_all_receive_matching_responses()
    {
        var socketPath = NewTempSocketPath();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        try
        {
            await using var server = new DaemonIpcServer(
                socketPath,
                async (request, token) =>
                {
                    // Небольшая задержка гарантирует пересечение обработчиков во времени.
                    await Task.Delay(30, token);
                    return DaemonProtocol.Success(request.Id, new DaemonActionResult(true, $"echo:{request.Id}"));
                });
            await server.StartAsync(cts.Token);

            var tasks = Enumerable.Range(1, 10)
                .Select(async index =>
                {
                    var id = $"client-{index}";
                    var client = new DaemonIpcClient(socketPath);
                    var response = await client.SendAsync(
                        new DaemonRequest(id, DaemonMethods.Ping),
                        cancellationToken: cts.Token);
                    return (ExpectedId: id, Response: response);
                })
                .ToArray();

            var results = await Task.WhenAll(tasks);

            foreach (var (expectedId, response) in results)
            {
                Assert.True(response.Ok);
                Assert.Equal(expectedId, response.Id);
                Assert.True(response.Result.HasValue);

                var action = response.Result.GetValueOrDefault().Deserialize<DaemonActionResult>(DaemonProtocol.JsonOptions);
                Assert.NotNull(action);
                Assert.Equal($"echo:{expectedId}", action.Message);
            }
        }
        finally
        {
            TryCleanupPath(socketPath);
        }
    }

    [Fact]
    public async Task Oversized_request_is_rejected_without_crashing_server()
    {
        var socketPath = NewTempSocketPath();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        try
        {
            var dispatcher = new DaemonRequestDispatcher();
            await using var server = new DaemonIpcServer(socketPath, dispatcher.HandleAsync);
            await server.StartAsync(cts.Token);

            // Отправляем строку на 64 байта длиннее MaxMessageBytes напрямую в сокет,
            // обходя клиентскую проверку размера, чтобы проверить защиту сервера.
            var oversized = new byte[DaemonProtocol.MaxMessageBytes + 65];
            Array.Fill(oversized, (byte)'a');
            oversized[^1] = (byte)'\n';

            using (var rawSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                await rawSocket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
                using var stream = new NetworkStream(rawSocket, ownsSocket: false);

                await stream.WriteAsync(oversized, cts.Token);
                await stream.FlushAsync(cts.Token);

                var line = await DaemonProtocol.ReadUtf8LineAsync(stream, DaemonProtocol.MaxMessageBytes, cts.Token);
                Assert.Equal(DaemonProtocol.LineReadStatus.Ok, line.Status);
                Assert.NotNull(line.Line);
                Assert.False(string.IsNullOrWhiteSpace(line.Line));

                var errorResponse = JsonSerializer.Deserialize<DaemonResponse>(line.Line, DaemonProtocol.JsonOptions);
                Assert.NotNull(errorResponse);
                Assert.False(errorResponse.Ok);
                Assert.NotNull(errorResponse.Error);
                Assert.Contains("too large", errorResponse.Error, StringComparison.OrdinalIgnoreCase);
            }

            // Сервер обязан остаться в строю и продолжать отвечать следующим клиентам.
            var client = new DaemonIpcClient(socketPath);
            var ping = await client.PingAsync(cancellationToken: cts.Token);
            Assert.Equal(Environment.ProcessId, ping.ProcessId);
        }
        finally
        {
            TryCleanupPath(socketPath);
        }
    }

    [Fact]
    public async Task Start_stop_restart_and_shutdown_dispatch_via_ipc()
    {
        var socketPath = NewTempSocketPath();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        string? startedBy = null;
        string? stoppedBy = null;
        bool? stoppedUnloadDriver = null;
        string? restartedBy = null;
        var shutdownRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var dispatcher = new DaemonRequestDispatcher(
                onShutdown: () => shutdownRequested.TrySetResult(),
                start: (who, _) =>
                {
                    startedBy = who;
                    return Task.FromResult(new EngineOutcome(true, "Движки поднимаются."));
                },
                stop: (who, unloadDriver, _) =>
                {
                    stoppedBy = who;
                    stoppedUnloadDriver = unloadDriver;
                    return Task.FromResult("Остановлено.");
                },
                restart: (who, _) =>
                {
                    restartedBy = who;
                    return Task.FromResult(new EngineOutcome(false, "Не задана подписка."));
                });

            await using var server = new DaemonIpcServer(socketPath, dispatcher.HandleAsync);
            await server.StartAsync(cts.Token);

            var client = new DaemonIpcClient(socketPath);

            var startResult = await client.StartAsync("gui", cancellationToken: cts.Token);
            Assert.True(startResult.Ok);
            Assert.Equal("Движки поднимаются.", startResult.Message);
            Assert.Equal("gui", startedBy);

            var stopResult = await client.StopAsync("cli", unloadDriver: false, cancellationToken: cts.Token);
            Assert.True(stopResult.Ok);
            Assert.Equal("Остановлено.", stopResult.Message);
            Assert.Equal("cli", stoppedBy);
            Assert.False(stoppedUnloadDriver);

            var restartResult = await client.RestartAsync("tray", cancellationToken: cts.Token);
            Assert.False(restartResult.Ok);
            Assert.Equal("Не задана подписка.", restartResult.Message);
            Assert.Equal("tray", restartedBy);

            var shutdownResult = await client.ShutdownAsync(cancellationToken: cts.Token);
            Assert.True(shutdownResult.Ok);

            await shutdownRequested.Task.WaitAsync(TimeSpan.FromSeconds(3), cts.Token);
        }
        finally
        {
            TryCleanupPath(socketPath);
        }
    }

    [Fact]
    public async Task Stale_socket_file_is_cleaned_up_on_start_and_removed_on_dispose()
    {
        var socketPath = NewTempSocketPath();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        try
        {
            // Имитируем устаревший файл сокета, оставшийся на диске после аварийного выхода.
            await File.WriteAllTextAsync(socketPath, "stale", cts.Token);
            Assert.True(Path.Exists(socketPath));
            Assert.False(await DaemonIpcClient.IsListeningAsync(socketPath, cts.Token));

            var dispatcher = new DaemonRequestDispatcher();
            var server = new DaemonIpcServer(socketPath, dispatcher.HandleAsync);

            try
            {
                await server.StartAsync(cts.Token);
                Assert.True(await DaemonIpcClient.IsListeningAsync(socketPath, cts.Token));

                // Повторный сервер на тот же живой сокет обязан отказаться и не стереть файл первого.
                await using (var duplicate = new DaemonIpcServer(socketPath, dispatcher.HandleAsync))
                {
                    await Assert.ThrowsAsync<IOException>(() => duplicate.StartAsync(cts.Token));
                }

                Assert.True(await DaemonIpcClient.IsListeningAsync(socketPath, cts.Token));
                var ping = await new DaemonIpcClient(socketPath).PingAsync(cancellationToken: cts.Token);
                Assert.Equal(Environment.ProcessId, ping.ProcessId);
            }
            finally
            {
                await server.DisposeAsync();
            }

            Assert.False(Path.Exists(socketPath));
            Assert.False(await DaemonIpcClient.IsListeningAsync(socketPath, cts.Token));
        }
        finally
        {
            TryCleanupPath(socketPath);
        }
    }
}
