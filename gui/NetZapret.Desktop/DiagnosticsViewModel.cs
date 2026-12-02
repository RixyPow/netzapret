using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using NetZapret.Supervisor;

namespace NetZapret.Desktop;

internal sealed class DiagnosticsViewModel : INotifyPropertyChanged
{
    private const int LogLimit = 32 * 1024;
    private static readonly HttpClient WebClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxResponseHeadersLength = 32,
    });
    private static readonly Regex WebLinks = new(@"https?://[^\s<>""']+",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IEngineController? _controller;
    private readonly string? _windowsInstallation;
    private readonly CancellationToken _lifetime;
    private CancellationTokenSource? _operation;
    private bool _isCheck = true;

    public DiagnosticsViewModel(IEngineController? controller = null, string? windowsInstallation = null,
        CancellationToken lifetime = default)
    {
        _controller = controller;
        _windowsInstallation = windowsInstallation;
        _lifetime = lifetime;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsCheck => _isCheck;
    public bool IsDiagnostics => !_isCheck;
    public bool IsBusy => _operation is not null;
    public bool CanRun => !IsBusy;
    public string Target { get; set; } = string.Empty;
    public string CheckResult { get; private set; } = string.Empty;
    public string DiagnosticsResult { get; private set; } = string.Empty;

    internal void Select(bool check)
    {
        _isCheck = check;
        RaiseChanged();
    }

    internal void Cancel() => _operation?.Cancel();

    internal async Task RunAsync()
    {
        if (IsBusy || _lifetime.IsCancellationRequested)
            return;

        bool check = IsCheck;
        var target = check ? ParseAddress(Target) : null;
        if (check && target is null)
        {
            CheckResult = "Введите домен или адрес HTTP(S) без логина и пароля.";
            RaiseChanged();
            return;
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _operation = operation;
        SetResult(check, check ? "Проверяем DNS и ответ сайта…" : "Читаем состояние службы…");

        try
        {
            string result = target is not null
                ? await ProbeAsync(target, operation.Token)
                : await ReadDiagnosticsAsync(operation.Token);
            SetResult(check, result);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            SetResult(check, "Операция отменена.");
        }
        finally
        {
            _operation = null;
            RaiseChanged();
        }
    }

    internal static Uri? ParseAddress(string? value)
    {
        var input = value?.Trim() ?? string.Empty;
        if (input.Length is 0 or > 2048 || input.Any(char.IsWhiteSpace))
            return null;

        if (!input.Contains("://", StringComparison.Ordinal))
            input = "https://" + input;

        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http")
            || uri.UserInfo.Length > 0
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return null;

        return uri;
    }

    internal static async Task<string> ProbeAsync(Uri address, CancellationToken token)
    {
        string dns;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(address.DnsSafeHost, deadline.Token).ConfigureAwait(false);
                dns = addresses.Length > 0
                    ? string.Join(", ", addresses.Take(6).Select(ip => ip.ToString()))
                    : "адресов не получено";
            }
            catch (SocketException error)
            {
                dns = $"ошибка разрешения имени ({error.SocketErrorCode})";
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                dns = "истекло время ожидания";
            }
        }

        using var httpDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        httpDeadline.CancelAfter(TimeSpan.FromSeconds(8));
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        string http;
        try
        {
            var timer = Stopwatch.StartNew();
            using var response = await WebClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, httpDeadline.Token)
                .ConfigureAwait(false);
            http = $"HTTP {(int)response.StatusCode} · {timer.ElapsedMilliseconds} мс";
        }
        catch (HttpRequestException error)
        {
            http = error.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "HTTP: не разрешилось имя",
                HttpRequestError.SecureConnectionError => "HTTPS: ошибка TLS",
                HttpRequestError.ConnectionError => "HTTP: соединение не установлено",
                HttpRequestError.ProxyTunnelError => "HTTP: прокси не открыл туннель",
                _ => "HTTP: ответа получить не удалось",
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            http = "HTTP: истекло время ожидания";
        }

        return $"DNS: {dns}{Environment.NewLine}{http}";
    }

    private async Task<string> ReadDiagnosticsAsync(CancellationToken token)
    {
        var statusText = "Состояние службы недоступно.";
        if (_controller is not null)
        {
            try
            {
                var state = await _controller.ReadAsync(token).ConfigureAwait(false);
                statusText = $"{state.Detail}{Environment.NewLine}VPN: {state.Tunnel}{Environment.NewLine}Десинк: {state.Desync}";
            }
            catch (Exception error) when (error is Win32Exception or IOException or TimeoutException or InvalidOperationException
                                          or UnauthorizedAccessException)
            {
                statusText = "Не удалось запросить состояние службы.";
            }
        }

        string log;
        try
        {
            if (OperatingSystem.IsLinux())
                log = await ReadLinuxLogAsync(token).ConfigureAwait(false);
            else if (OperatingSystem.IsWindows() && _windowsInstallation is not null)
                log = await ReadWindowsLogAsync(_windowsInstallation, token).ConfigureAwait(false);
            else
                log = "Каталог журнала не найден.";
        }
        catch (Exception error) when (error is Win32Exception or IOException or TimeoutException or UnauthorizedAccessException)
        {
            log = "Журнал недоступен для чтения.";
        }

        return $"{Scrub(statusText)}{Environment.NewLine}{Environment.NewLine}Журнал службы{Environment.NewLine}{log}";
    }

    internal static async Task<string> ReadWindowsLogAsync(string root, CancellationToken token)
    {
        var filename = Path.Combine(root, "runtime", "supervisor.log");
        if (!File.Exists(filename))
            return "Журнал ещё не создан.";

        await using var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        bool trimmed = stream.Length > LogLimit;
        if (trimmed)
            stream.Seek(-LogLimit, SeekOrigin.End);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var output = await ReadLimitedAsync(reader, token).ConfigureAwait(false);
        return FormatLog(trimmed ? DropFirstLine(output) : output);
    }

    private static async Task<string> ReadLinuxLogAsync(CancellationToken token)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "/usr/bin/journalctl",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList =
                {
                    "--unit=netzapret.service", "--lines=35", "--output=short-iso", "--no-pager", "--quiet",
                },
            },
        };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        if (!process.Start())
            return "Не удалось открыть журнал systemd.";

        try
        {
            var output = ReadLimitedAsync(process.StandardOutput, deadline.Token, keepTail: true);
            var errors = ReadLimitedAsync(process.StandardError, deadline.Token, keepTail: true);
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, errors).ConfigureAwait(false);
            if (process.ExitCode != 0)
                return "Журнал systemd недоступен для вашей учётной записи.";

            return FormatLog(output.Result);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
    }

    private static async Task<string> ReadLimitedAsync(StreamReader reader, CancellationToken token, bool keepTail = false)
    {
        var result = new StringBuilder();
        var buffer = new char[1024];
        bool trimmed = false;
        while (keepTail || result.Length < LogLimit)
        {
            int toRead = keepTail ? buffer.Length : Math.Min(buffer.Length, LogLimit - result.Length);
            int count = await reader.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (count == 0)
                break;
            int excess = result.Length + count - LogLimit;
            if (excess > 0)
            {
                result.Remove(0, excess);
                trimmed = true;
            }
            result.Append(buffer, 0, count);
        }

        return trimmed ? DropFirstLine(result.ToString()) : result.ToString();
    }

    private static string DropFirstLine(string text)
    {
        int firstBreak = text.IndexOf('\n', StringComparison.Ordinal);
        return firstBreak >= 0 ? text[(firstBreak + 1)..] : string.Empty;
    }

    private static string FormatLog(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "Журнал пуст или недоступен для вашей учётной записи.";

        return Scrub(string.Join(Environment.NewLine,
            text.TrimEnd().Split('\n').TakeLast(35).Select(line => line.TrimEnd('\r'))));
    }

    private static string Scrub(string text) => WebLinks.Replace(LogSecrets.Scrub(text), "<ссылка скрыта>");

    private void SetResult(bool check, string result)
    {
        if (check)
            CheckResult = result;
        else
            DiagnosticsResult = result;
        RaiseChanged();
    }

    private void RaiseChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
