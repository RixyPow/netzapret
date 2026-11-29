using System.ComponentModel;
using System.Runtime.CompilerServices;
using NetZapret.Core.Rules;

namespace NetZapret.Desktop;

internal sealed class ProfileEditorViewModel : INotifyPropertyChanged
{
    private const int InlineVpnLimit = 4096;

    private string _rulesYaml = "mode: vpn\ndefault: { mode: proxy }\nrules: []\n";
    private string _vpnInput = "";
    private string? _importedVpn;
    private bool _busy;
    private string _status = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string RulesYaml
    {
        get => _rulesYaml;
        set
        {
            _rulesYaml = value ?? "";
            Notify();
        }
    }

    // Imported bodies stay outside the text box. Some supported files contain
    // megabytes of proxy entries, and only an inline key or URL is edited there.
    public string VpnSource
    {
        get => _importedVpn ?? VpnInput;
        set
        {
            var text = value ?? "";
            var inline = text.Length <= InlineVpnLimit && text.IndexOfAny(['\r', '\n']) < 0;
            SetVpnSource(text, inline);
        }
    }

    public string VpnInput
    {
        get => _vpnInput;
        set
        {
            var text = value ?? "";
            if (_vpnInput != text)
                SetVpnSource(text, inline: true);
        }
    }

    public bool HasImportedVpn => _importedVpn is not null;

    public bool CanEdit => !_busy;

    public bool IsError { get; private set; }

    public string Status => _status;

    public bool HasStatus => Status.Length > 0;

    public void ClearImportedVpn() => SetVpnSource("", inline: true);

    public Task CheckRulesAsync(CancellationToken token = default) => WorkAsync(async () =>
    {
        var yaml = RulesYaml;
        var count = await Task.Run(() => ProfileCompiler.ValidateRules(yaml), token);
        return $"Маршруты проверены. Активных правил — {count}.";
    });

    public Task OpenProfileAsync(string path, CancellationToken token = default) => WorkAsync(async () =>
    {
        var profile = await Task.Run(() => ProfileFiles.OpenAsync(path, token), token);
        RulesYaml = profile.RulesYaml;
        VpnSource = profile.VpnSource;
        return "Профиль открыт.";
    });

    public Task SaveProfileAsync(string path, CancellationToken token = default) => WorkAsync(async () =>
    {
        var profile = new ProfileDocument(RulesYaml, VpnSource);
        await Task.Run(() => ProfileFiles.SaveAsync(path, profile, token), token);
        return "Профиль сохранён.";
    });

    public Task ImportRulesAsync(string path, CancellationToken token = default) => WorkAsync(async () =>
    {
        RulesYaml = await Task.Run(async () =>
        {
            var yaml = await ProfileFiles.ReadTextAsync(path, token);
            ProfileCompiler.ValidateRules(yaml);
            return yaml;
        }, token);
        return "Маршруты загружены.";
    });

    public Task ImportVpnAsync(string path, CancellationToken token = default) => WorkAsync(async () =>
    {
        var text = await ProfileFiles.ReadTextAsync(path, token);
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("Файл VPN-источника пуст.");

        SetVpnSource(text, inline: false);
        return "VPN-источник загружен.";
    });

    public Task ExportRulesAsync(string path, CancellationToken token = default) => WorkAsync(async () =>
    {
        var yaml = RulesYaml;
        await Task.Run(async () =>
        {
            ProfileCompiler.ValidateRules(yaml);
            await ProfileFiles.WriteTextAsync(path, yaml, token);
        }, token);
        return "Файл правил сохранён.";
    });

    public Task ExportLinuxAsync(string path, CancellationToken token = default) => WorkAsync(async () =>
    {
        var profile = new ProfileDocument(RulesYaml, VpnSource);
        var compiled = await Task.Run(async () =>
        {
            var result = await ProfileCompiler.CompileLinuxAsync(profile.RulesYaml, profile.VpnSource, token);
            await ProfileFiles.WriteTextAsync(path, result.Json, token);
            return result;
        }, token);

        return $"Конфиг sing-box сохранён. Серверов — {compiled.ServerCount}."
            + (compiled.SkippedCount == 0 ? "" : $" Пропущено — {compiled.SkippedCount}.");
    });

    public void ShowError(string text) => SetStatus(text, error: true);

    private void SetVpnSource(string text, bool inline)
    {
        _vpnInput = inline ? text : "";
        _importedVpn = inline ? null : text;
        Notify(nameof(VpnSource));
        Notify(nameof(VpnInput));
        Notify(nameof(HasImportedVpn));
    }

    private async Task WorkAsync(Func<Task<string>> operation)
    {
        if (_busy)
            return;

        _busy = true;
        Notify(nameof(CanEdit));
        SetStatus("Выполняется…", error: false);
        try
        {
            SetStatus(await operation(), error: false);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Операция отменена.", error: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or RuleConfigurationException)
        {
            ShowError(error.Message);
        }
        catch (Exception)
        {
            ShowError("Не удалось выполнить операцию с профилем.");
        }
        finally
        {
            _busy = false;
            Notify(nameof(CanEdit));
        }
    }

    private void SetStatus(string status, bool error)
    {
        _status = status;
        IsError = error;
        Notify(nameof(Status));
        Notify(nameof(IsError));
        Notify(nameof(HasStatus));
    }

    private void Notify([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
