using System.ComponentModel;
using NetZapret.Proxy;

namespace NetZapret.Desktop;

internal sealed class SpeedViewModel : INotifyPropertyChanged
{
    private readonly Func<IProgress<SpeedReading>, CancellationToken, Task<SpeedResult>> _measure;
    private CancellationTokenSource? _operation;

    public SpeedViewModel(CancellationToken lifetime = default,
        Func<IProgress<SpeedReading>, CancellationToken, Task<SpeedResult>>? measure = null)
    {
        Lifetime = lifetime;
        _measure = measure ?? new SpeedTest().RunAsync;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public CancellationToken Lifetime { get; set; }

    public bool IsRunning => _operation is not null;

    public bool CanStart => !IsRunning;

    public string Phase { get; private set; } = "";

    public double ProgressValue { get; private set; }

    public string Delay { get; private set; } = "—";

    public string Download { get; private set; } = "—";

    public string Upload { get; private set; } = "—";

    public string Details { get; private set; } = "";

    public async Task RunAsync()
    {
        if (!CanStart || Lifetime.IsCancellationRequested)
            return;

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        operation.CancelAfter(TimeSpan.FromMinutes(1));
        _operation = operation;
        Phase = "Подключение";
        Details = "";
        Delay = Download = Upload = "—";
        ProgressValue = 0;
        Notify();

        try
        {
            var progress = new Progress<SpeedReading>(reading =>
            {
                if (_operation != operation)
                    return;

                Phase = reading.Phase switch
                {
                    SpeedPhase.Ping => "Задержка",
                    SpeedPhase.Download => "Скачивание",
                    SpeedPhase.Upload => "Отдача",
                    _ => "Подключение",
                };
                ProgressValue = 100 * Math.Clamp(reading.Fraction, 0, 1);
                Notify();
            });
            var result = await _measure(progress, operation.Token);
            Delay = Format(result.PingMs, "мс");
            Download = Format(result.DownMbps, "Мбит/с");
            Upload = Format(result.UpMbps, "Мбит/с");
            Details = result.Problem ?? (result.Address is { } address ? $"Адрес выхода — {address}" : "");
            Phase = result.Problem is null ? "Замер завершён" : "Замер завершён с ошибкой";
        }
        catch (OperationCanceledException)
        {
            Phase = "Замер остановлен";
        }
        catch (Exception)
        {
            Phase = "Ошибка замера";
            Details = "Не удалось измерить скорость соединения.";
        }
        finally
        {
            _operation = null;
            Notify();
        }
    }

    public void Stop() => _operation?.Cancel();

    private static string Format(double? value, string unit) => value is { } number ? $"{number:F1} {unit}" : "—";

    private void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
