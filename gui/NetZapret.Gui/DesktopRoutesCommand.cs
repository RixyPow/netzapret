using System.IO;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using YamlDotNet.Core;

namespace NetZapret.Gui;

internal static class DesktopRoutesCommand
{
    private const string DefaultDesyncRecipe = "multidisorder";

    public static int Run(string[] args)
    {
        if (args is not [DesktopWindowsRoutes.Switch, var payload])
            return DesktopWindowsRoutes.InvalidRequest;

        // The caller's working directory does not select an elevated write target.
        if (InstallRoot.Find(AppContext.BaseDirectory, AppContext.BaseDirectory) is not { } root)
            return 1;
        try
        {
            Directory.SetCurrentDirectory(root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 1;
        }

        try
        {
            var routes = DesktopWindowsRoutes.Decode(payload);
            using var supervisor = SupervisorLock.TryAcquire();
            if (supervisor is null)
                return DesktopWindowsRoutes.EnginesRunning;

            var settings = AppSettings.TryLoad(AppSettings.DefaultPath, out var read);
            if (read == AppSettings.ReadResult.Unreadable)
                return 1;

            bool usesDesync = routes.Any(route => route.Mode == RoutingMode.Desync);
            bool usesVpn = routes.Any(route => route.Mode == RoutingMode.Proxy);
            bool usesDirect = routes.Any(route => route.Mode == RoutingMode.Direct);
            if ((usesDesync && !CanApplyDesync(settings)) || (usesVpn && !settings.TunnelCarriesRoutes)
                || (usesDirect && settings.Engines.IgnoreExclusions && settings.Engines.Tunnel))
                return DesktopWindowsRoutes.UnsupportedMode;

            var path = UserRulesFile.DefaultPath;
            var current = File.Exists(path) ? File.ReadAllText(path) : null;
            var merged = DesktopWindowsRoutes.Merge(current, routes, DefaultDesyncRecipe);
            ReplaceRules(path, current, merged);
            return 0;
        }
        catch (Exception error) when (error is RuleConfigurationException or YamlException)
        {
            Journal.Write("маршруты", error.Message);
            return DesktopWindowsRoutes.InvalidRequest;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Journal.Write("маршруты", error.Message);
            return 1;
        }
    }

    private static bool CanApplyDesync(AppSettings settings)
    {
        if (!settings.NeedsDesync || ZapretPaths.FindPreset(settings.PresetName!) is not { } presetPath
            || ZapretPaths.Discover() is not { } paths || RecipeCatalog.Find(DefaultDesyncRecipe) is not { } recipe)
            return false;

        var preset = new PresetReader().Load(presetPath);
        var providers = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory));
        return RecipeCatalog.Check(recipe, preset, providers).Runnable;
    }

    private static void ReplaceRules(string path, string? previous, string merged)
    {
        var temporary = path + "." + Path.GetRandomFileName();
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var writer = new StreamWriter(stream);
                writer.Write(merged);
            }

            if (previous is null)
            {
                File.Move(temporary, path);
                return;
            }

            if (!string.Equals(File.ReadAllText(path), previous, StringComparison.Ordinal))
                throw new IOException("Windows-маршруты изменились во время применения. Повторите операцию.");

            File.Replace(temporary, path, destinationBackupFileName: null);
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }
}
