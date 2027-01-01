using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace NetZapret.BenchMod;

internal sealed record Transfer(long Received, long Target, double? Mbps, string? Problem = null,
    double? ElapsedMs = null, double? PauseMs = null)
{
    internal bool Finished => Received == Target && Mbps > 0 && Problem == null;
    internal string Description => Finished ? $"{Target / 1048576} МиБ · {BenchReport.Value(Mbps)} Мбит/с"
        : $"{Problem ?? "Обрыв"} · {Received:N0} из {Target:N0} Б"
            + (Received >= 65536 && ElapsedMs >= 1000 ? $" · до остановки {Received * 8d / ElapsedMs / 1000:0.##} Мбит/с" : "");
}

internal static class BenchEvidence
{
    // Только фиксированные сообщения: исключение может содержать служебные адреса.
    internal static string Reason(Exception ex) => ex switch
    {
        OperationCanceledException => "Время истекло",
        HttpRequestException { StatusCode: { } code } => $"HTTP {(int)code}",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "Ошибка TLS",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "Не найден адрес узла",
        HttpRequestException => "Ошибка соединения",
        IOException => "Соединение прервано",
        _ => "Проба не завершена"
    };

    internal static async Task<Transfer> DownloadAsync(HttpClient client, bool full, bool independent, CancellationToken ct)
    {
        int target = (independent ? 32 : full ? 10 : 1) * 1048576;
        int total = 0;
        var timer = new Stopwatch();
        double last = 0, pause = 0;
        Transfer End(string? error)
        {
            double elapsed = timer.Elapsed.TotalMilliseconds;
            return new(total, target, total == target && elapsed > 0 ? total * 8d / elapsed / 1000 : null,
                error, timer.IsRunning ? elapsed : null, timer.IsRunning ? Math.Max(pause, elapsed - last) : null);
        }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, independent
                ? "https://fsn1-speed.hetzner.com/100MB.bin" : $"https://speed.cloudflare.com/__down?bytes={target}");
            if (independent) request.Headers.Range = new RangeHeaderValue(0, target - 1);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.OK && !(independent && response.StatusCode == HttpStatusCode.PartialContent))
                return End($"HTTP {(int)response.StatusCode}");
            var headers = response.Content.Headers;
            if (headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return End("Сжатый ответ");
            if (headers.ContentType?.MediaType is "text/html" or "application/json")
                return End("Вместо файла пришла страница");
            if (response.StatusCode == HttpStatusCode.PartialContent
                && (headers.ContentRange?.From != 0 || headers.ContentRange.To != target - 1))
                return End("Другой диапазон байтов");
            if (headers.ContentLength is long length && (length < target || (!independent && length != target)))
                return End("Не совпал размер ответа");
            using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[65536];
            timer.Start();
            while (total < target)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(target - total, buffer.Length)), ct);
                if (read == 0) return End("Ранний конец файла");
                double now = timer.Elapsed.TotalMilliseconds;
                pause = Math.Max(pause, now - last);
                last = now;
                total += read;
            }
            return End(null);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            return End(Reason(ex));
        }
    }

    // Проверяем две публичные функции, не запускаем чужой скрипт и не открываем
    // соединение по адресу из ответа. Токены и вход в аккаунт не нужны.
    internal static async Task<string> ServiceAsync(HttpClient client, bool player, CancellationToken ct)
    {
        var url = player ? "https://www.youtube.com/iframe_api" : "https://discord.com/api/v10/gateway";
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK) return $"HTTP {(int)response.StatusCode}";
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[32769];
        int n = 0;
        while (n < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(n), ct);
            if (read == 0) break;
            n += read;
        }
        if (n == 0 || n == buffer.Length) return "Неожиданный размер ответа";
        if (player)
        {
            var script = Encoding.UTF8.GetString(buffer, 0, n);
            return response.Content.Headers.ContentType?.MediaType is "application/javascript" or "text/javascript"
                && script.Contains("YT") && script.Contains("widgetapi") ? "Скрипт загружен" : "Скрипт не распознан";
        }
        try
        {
            using var data = JsonDocument.Parse(buffer.AsMemory(0, n));
            if (data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty("url", out var urlField)
                && urlField.ValueKind == JsonValueKind.String && Uri.TryCreate(urlField.GetString(), UriKind.Absolute, out var gateway)
                && gateway.Scheme == "wss" && gateway.Host == "gateway.discord.gg") return "Адрес шлюза получен";
        }
        catch (JsonException) { }
        return "Ответ не распознан";
    }
}
