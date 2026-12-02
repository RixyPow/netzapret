using System.Diagnostics;

namespace NetZapret.Linux;

internal static class Command
{
    public static async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken token, string? input = null, string? workingDirectory = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
        };
        if (workingDirectory is not null)
            start.WorkingDirectory = workingDirectory;

        start.Environment["LC_ALL"] = "C";

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var process = Process.Start(start) ?? throw new IOException($"Не удалось запустить {executable}.");
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);

        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token);
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync(deadline.Token);

            if (process.ExitCode != 0)
                throw new IOException($"{Path.GetFileName(executable)}: {(await error).Trim()}");

            return await output;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }

            await process.WaitForExitAsync(CancellationToken.None);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(executable)} не завершился за 10 секунд.");
        }
    }
}
