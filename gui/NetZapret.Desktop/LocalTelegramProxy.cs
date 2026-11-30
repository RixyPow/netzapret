using System.Diagnostics;
using NetZapret.Core;

namespace NetZapret.Desktop;

internal sealed class LocalTelegramProxy(string executable) : IDisposable
{
    private Process? _process;

    internal bool IsRunning => _process is { HasExited: false };

    internal static ProcessStartInfo LaunchInfo(string path, int port, string secret)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        if (!TgWsProxy.IsSecret(secret))
            throw new ArgumentException("Некорректный секрет прокси.", nameof(secret));

        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in TgWsProxy.Arguments(port))
            info.ArgumentList.Add(argument);
        foreach (var variable in info.Environment.Keys.Where(key => key.StartsWith("TG_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(variable);
        // The engine reports listener readiness at INFO level.
        info.Environment["RUST_LOG"] = "tg_ws_proxy_rs::server=info";
        info.Environment[TgWsProxy.SecretVariable] = secret;
        return info;
    }

    internal async Task StartAsync(int port, string secret, CancellationToken token)
    {
        if (IsRunning)
            throw new InvalidOperationException("Прокси уже запущен.");

        Stop();
        token.ThrowIfCancellationRequested();
        if (!File.Exists(executable))
            throw new FileNotFoundException("В комплекте NetZapret отсутствует движок TG Proxy.");

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new Process { StartInfo = LaunchInfo(executable, port, secret), EnableRaisingEvents = true };
        process.OutputDataReceived += ReadLine;
        process.ErrorDataReceived += ReadLine;
        process.Exited += (_, _) => ready.TrySetException(new IOException("Движок завершился до запуска прокси. Проверьте, свободен ли порт."));
        try
        {
            process.Start();
            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
        }
        catch
        {
            if (ReferenceEquals(_process, process))
                Stop();
            else
                process.Dispose();
            throw;
        }

        void ReadLine(object sender, DataReceivedEventArgs args)
        {
            if (args.Data?.Contains(TgWsProxy.ListeningMarker, StringComparison.Ordinal) == true)
                ready.TrySetResult();
        }
    }

    internal void Stop()
    {
        if (_process is not { } process)
            return;

        try
        {
            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit(1000);
            }
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }

        process.Dispose();
        _process = null;
    }

    public void Dispose() => Stop();
}
