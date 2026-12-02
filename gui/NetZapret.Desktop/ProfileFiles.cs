using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace NetZapret.Desktop;

internal sealed record ProfileDocument(string RulesYaml, string VpnSource, LinuxProfileOptions? LinuxOptions = null,
    bool SetupComplete = false, bool LightTheme = false);

internal static class ProfileFiles
{
    private const int Version = 1;
    private const int MaxTextBytes = 5_000_000;
    private const int MaxProfileBytes = 16_000_000;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions ProfileJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        WriteIndented = true,
    };

    internal static async Task<ProfileDocument> OpenAsync(string path, CancellationToken token)
    {
        var contents = await ReadAsync(path, MaxProfileBytes, token);
        ProfileFile? file;
        try
        {
            file = JsonSerializer.Deserialize<ProfileFile>(contents, ProfileJson);
        }
        catch (JsonException)
        {
            // Parser exceptions can include text from the profile, which contains credentials.
            throw new InvalidDataException("Не удалось прочитать файл профиля.");
        }

        if (file is null)
            throw new InvalidDataException("Не удалось прочитать файл профиля.");

        if (file.Version != Version)
            throw new InvalidDataException("Версия файла профиля не поддерживается.");

        return new ProfileDocument(file.RulesYaml, file.VpnSource, file.LinuxOptions, file.SetupComplete, file.LightTheme);
    }

    internal static Task SaveAsync(string path, ProfileDocument document, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = new ProfileFile(Version, document.RulesYaml, document.VpnSource, document.LinuxOptions,
            document.SetupComplete, document.LightTheme);
        var contents = JsonSerializer.SerializeToUtf8Bytes(file, ProfileJson);

        if (contents.Length > MaxProfileBytes)
            throw new InvalidDataException("Файл профиля превышает допустимый размер.");

        return WriteAsync(path, contents, token);
    }

    internal static Task<string> ReadTextAsync(string path, CancellationToken token) =>
        ReadAsync(path, MaxTextBytes, token);

    internal static Task WriteTextAsync(string path, string contents, CancellationToken token, bool overwrite = true)
    {
        token.ThrowIfCancellationRequested();
        return WriteAsync(path, Utf8.GetBytes(contents), token, overwrite);
    }

    private static async Task<string> ReadAsync(string path, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = file.Length;

        if (length > limit)
            throw new InvalidDataException("Файл превышает допустимый размер.");

        using var contents = new MemoryStream((int)length);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var count = await file.ReadAsync(buffer, token);
            if (count == 0)
                break;

            if (contents.Length + count > limit)
                throw new InvalidDataException("Файл превышает допустимый размер.");

            contents.Write(buffer, 0, count);
        }

        token.ThrowIfCancellationRequested();
        contents.Position = 0;
        using var reader = new StreamReader(contents, Utf8, detectEncodingFromByteOrderMarks: true);
        try
        {
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("Не удалось прочитать файл как текст.");
        }
    }

    private static async Task WriteAsync(string path, ReadOnlyMemory<byte> contents, CancellationToken token, bool overwrite = true)
    {
        token.ThrowIfCancellationRequested();
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".netzapret-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };

        if (OperatingSystem.IsLinux())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var created = false;
        try
        {
            await using (var file = OperatingSystem.IsWindows()
                ? CreatePrivateWindowsFile(temporary)
                : new FileStream(temporary, options))
            {
                created = true;
                await file.WriteAsync(contents, token);
                await file.FlushAsync(token);
            }

            token.ThrowIfCancellationRequested();
            if (overwrite && OperatingSystem.IsWindows() && File.Exists(destination))
                File.Replace(temporary, destination, destinationBackupFileName: null);
            else
                File.Move(temporary, destination, overwrite: overwrite && !OperatingSystem.IsWindows());
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreatePrivateWindowsFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new IOException("Не удалось определить владельца файла профиля.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));

        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096,
            FileOptions.Asynchronous, security);
    }

    private sealed record ProfileFile(int Version, string RulesYaml, string VpnSource, LinuxProfileOptions? LinuxOptions = null,
        bool SetupComplete = false, bool LightTheme = false);
}
