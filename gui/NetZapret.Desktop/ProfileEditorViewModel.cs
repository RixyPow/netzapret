using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using NetZapret.Core.Rules;

namespace NetZapret.Desktop;

internal sealed class ProfileEditorViewModel : INotifyPropertyChanged
{
    private const int InlineVpnLimit = 4096;
    private static readonly JsonSerializerOptions ManagedJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private string _rulesYaml = "mode: vpn\ndefault: { mode: proxy }\nrules: []\n";
    private string _vpnInput = "";
    private string? _importedVpn;
    private bool _busy;
    private string _status = "";
    private string _selectedMode = ProfileCompiler.VpnMode;
    private string _selectedDns = "Google";
    private bool _useWarp;
    private bool _dnsThroughTunnel;
    private bool _manageSystemDns;
    private string _outputInterface = "";
    private string _desyncDomains = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    internal event EventHandler? DocumentChanged;

    public string RulesYaml
    {
        get => _rulesYaml;
        set
        {
            Set(ref _rulesYaml, value ?? "");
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

    public string[] ModeChoices { get; } = [ProfileCompiler.VpnMode, ProfileCompiler.DesyncMode, ProfileCompiler.HybridMode];

    public string SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (ModeChoices.Contains(value) && Set(ref _selectedMode, value))
            {
                Notify(nameof(UsesVpn));
                Notify(nameof(UsesDesync));
            }
        }
    }

    public bool UsesVpn => SelectedMode is ProfileCompiler.VpnMode or ProfileCompiler.HybridMode;

    public bool UsesDesync => SelectedMode is ProfileCompiler.DesyncMode or ProfileCompiler.HybridMode;

    public bool UseWarp
    {
        get => _useWarp;
        set => Set(ref _useWarp, value);
    }

    public string[] DnsChoices => ProfileCompiler.DnsChoices;

    public string SelectedDns
    {
        get => _selectedDns;
        set
        {
            if (DnsChoices.Contains(value))
                Set(ref _selectedDns, value);
        }
    }

    public bool DnsThroughTunnel
    {
        get => _dnsThroughTunnel;
        set => Set(ref _dnsThroughTunnel, value);
    }

    public bool ManageSystemDns
    {
        get => _manageSystemDns;
        set => Set(ref _manageSystemDns, value);
    }

    public string OutputInterface
    {
        get => _outputInterface;
        set => Set(ref _outputInterface, value ?? "");
    }

    public string DesyncDomains
    {
        get => _desyncDomains;
        set => Set(ref _desyncDomains, value ?? "");
    }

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
        Restore(profile);
        return "Профиль открыт.";
    });

    public Task SaveProfileAsync(string path, CancellationToken token = default) => WorkAsync(async () =>
    {
        var profile = Snapshot();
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
        var options = LinuxOptions();
        var compiled = await Task.Run(async () =>
        {
            var result = await ProfileCompiler.CompileLinuxAsync(profile.RulesYaml, profile.VpnSource, options, token);
            await ProfileFiles.WriteTextAsync(path, result.Json, token);
            return result;
        }, token);

        return $"Конфиг sing-box сохранён. Серверов — {compiled.ServerCount}."
            + (compiled.SkippedCount == 0 ? "" : $" Пропущено — {compiled.SkippedCount}.");
    });

    public Task ExportManagedLinuxAsync(string path, CancellationToken token = default) => WorkAsync(async () =>
    {
        await WriteManagedLinuxAsync(path, token);
        return "Профиль Linux готов к применению.";
    });

    internal Task WriteManagedLinuxAsync(string path, CancellationToken token)
    {
        var document = Snapshot();
        var options = document.LinuxOptions! with { ManageSystemDns = UsesVpn && ManageSystemDns };
        return Task.Run(async () =>
        {
            var profile = await ProfileCompiler.CompileManagedLinuxAsync(document.RulesYaml, document.VpnSource, options, token);
            await ProfileFiles.WriteTextAsync(path, JsonSerializer.Serialize(profile, ManagedJson), token);
        }, token);
    }

    internal ProfileDocument Snapshot() => new(RulesYaml, VpnSource, LinuxOptions());

    internal void Restore(ProfileDocument profile)
    {
        RulesYaml = profile.RulesYaml;
        VpnSource = profile.VpnSource;
        LoadLinuxOptions(profile.LinuxOptions ?? new LinuxProfileOptions());
    }

    internal void UseRoutingTemplate(RoutingTemplate template)
    {
        RulesYaml = RoutingTemplates.Apply(RulesYaml, template);
        SelectedMode = template.Mode;
        SetStatus($"Применён шаблон «{template.Title}». Проверьте правила перед запуском.", error: false);
    }

    internal void AddRoute(MatchKind match, string input, RoutingMode mode)
    {
        RulesYaml = RoutingTemplates.Upsert(RulesYaml, match, input, mode);
        SetStatus("Маршрут сохранён в профиле. Примените профиль, чтобы обновить движки.", error: false);
    }

    internal void RemoveRoute(MatchKind match, string input)
    {
        RulesYaml = RoutingTemplates.Remove(RulesYaml, match, input);
        SetStatus("Маршрут удалён из профиля.", error: false);
    }

    public void ShowError(string text) => SetStatus(text, error: true);

    internal void ShowProgress(string text) => SetStatus(text, error: false);

    private LinuxProfileOptions LinuxOptions() => new(SelectedMode, UseWarp, SelectedDns, DnsThroughTunnel,
        OutputInterface, DesyncDomains, ManageSystemDns);

    private void LoadLinuxOptions(LinuxProfileOptions options)
    {
        SelectedMode = ModeChoices.Contains(options.Mode) ? options.Mode : ProfileCompiler.VpnMode;
        SelectedDns = DnsChoices.Contains(options.Dns) ? options.Dns : "Google";
        UseWarp = options.UseWarp;
        DnsThroughTunnel = options.DnsThroughTunnel;
        ManageSystemDns = options.ManageSystemDns;
        OutputInterface = options.OutputInterface;
        DesyncDomains = options.DesyncDomains;
    }

    private void SetVpnSource(string text, bool inline)
    {
        if (_vpnInput == (inline ? text : "") && _importedVpn == (inline ? null : text))
            return;

        _vpnInput = inline ? text : "";
        _importedVpn = inline ? null : text;
        Notify(nameof(VpnSource));
        Notify(nameof(VpnInput));
        Notify(nameof(HasImportedVpn));
        DocumentChanged?.Invoke(this, EventArgs.Empty);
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

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        Notify(property);
        DocumentChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }
}
