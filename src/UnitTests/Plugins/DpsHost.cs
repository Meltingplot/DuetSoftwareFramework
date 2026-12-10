using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetPluginService;
using DuetPluginService.Commands;
using DuetPluginService.IPC;
using DuetPluginService.PermissionManagers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Plugins;

using DcsPluginService = DuetControlServer.IPC.Processors.PluginService;
using File = System.IO.File;
using Settings = DuetPluginService.Settings;

/// <summary>
/// DuetPluginService (DPS) in-process, with the services wired like DuetPluginService/Program.cs:94-102 and started in the order of the generic host
/// (PluginService, then CommandService). DPS reaches DCS through a <see cref="DcsBridge"/> for both its plugin service connection and the command
/// connections it opens itself (ResolvePath, SetPluginProcess, WriteMessage, SetUpdateStatus).
/// The settings point to a temporary directory: AppArmor profiles go to a directory of their own, apparmor_parser, the Python package installer and the
/// package managers are replaced by <see cref="FakeTool"/> scripts that record their arguments, and the profile template is a copy of the one that DSF ships
/// (pkg/common/duetpluginservice/opt/dsf/conf/apparmor.conf), systemd-run and the systemctl commands that check, mask and unmask units are <see cref="FakeTool"/> scripts as well, aa-exec is a <see cref="FakeAppArmorExec"/>,
/// and the records of masked units and the unit directories of packages are below the temporary directory too.
/// The template and a settings file are in a directory conf like the packages install them in /opt/dsf/conf, so that nobody but the user of the test may
/// change them, which the root service checks (<see cref="ServicePrivileges.ForSettingsFile"/>, <see cref="RootSettingsFiles"/>). The tests run as a regular
/// user. By default DPS is
/// the service that runs as dsf user (duetpluginservice.service); with privileged set, <see cref="ServicePrivileges"/> makes it take the code paths of the
/// root service (duetpluginservice-root.service), which then run as the user of the test, with the fake tools
/// </summary>
public sealed class DpsHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly List<IHostedService> _startedServices = [];

    private DpsHost(ServiceProvider provider, DpsLog log, string directory, Settings settings, DcsBridge? bridge)
    {
        _provider = provider;
        Log = log;
        Directory = directory;
        Settings = settings;
        Bridge = bridge;
    }

    /// <summary>
    /// Temporary directory of this instance (tools, settings and AppArmor profiles)
    /// </summary>
    public string Directory { get; }

    /// <summary>
    /// Settings of DPS
    /// </summary>
    public Settings Settings { get; }

    /// <summary>
    /// Settings file that the root service checks at start like /opt/dsf/conf/plugins.json. DPS takes its settings from <see cref="Settings"/>
    /// </summary>
    public string SettingsFile => Path.Combine(Directory, "conf", "plugins.json");

    /// <summary>
    /// Privileges of DPS
    /// </summary>
    public ServicePrivileges Privileges => _provider.GetRequiredService<ServicePrivileges>();

    /// <summary>
    /// Bridge to DCS or null if DPS runs without DCS
    /// </summary>
    public DcsBridge? Bridge { get; }

    /// <summary>
    /// Services of DPS
    /// </summary>
    public IServiceProvider Services => _provider;

    /// <summary>
    /// Plugins and processes known to DPS
    /// </summary>
    public PluginStore Store => _provider.GetRequiredService<PluginStore>();

    /// <summary>
    /// Application lifetime of DPS
    /// </summary>
    public ApplicationLifetime Lifetime => (ApplicationLifetime)_provider.GetRequiredService<IHostApplicationLifetime>();

    /// <summary>
    /// Log of DPS
    /// </summary>
    public DpsLog Log { get; }

    /// <summary>
    /// Create a DPS command like CommandService does for a command from DCS
    /// </summary>
    /// <typeparam name="T">Command type</typeparam>
    /// <returns>Command instance</returns>
    public T Create<T>() where T : DuetAPI.Commands.BaseCommand => _provider.GetRequiredService<CommandFactory>().Create<T>();

    /// <summary>
    /// Start DPS
    /// </summary>
    /// <param name="dcs">DCS host with IPC services or null to run DPS without DCS (SocketPath then points to a missing socket)</param>
    /// <param name="pluginDirectory">Plugin directory, shared with DCS (DCS Settings.PluginDirectory) for tests that go through DCS</param>
    /// <param name="configure">Optional callback to change the settings</param>
    /// <param name="register">Whether to start CommandService, which registers DPS as plugin service of DCS</param>
    /// <param name="asRoot">Whether DCS treats the connections of DPS as the ones of the root plugin service (DPS itself still runs as regular user)</param>
    /// <param name="privileged">Whether DPS takes the code paths of the root plugin service (<see cref="ServicePrivileges.IsPrivileged"/>)</param>
    /// <param name="userId">User ID that DPS assumes to run as (<see cref="ServicePrivileges.UserId"/>) or null for the one of the test</param>
    /// <param name="changeSettingsFile">Optional callback to change the settings file (<see cref="SettingsFile"/>) before DPS checks it</param>
    /// <returns>Started DPS</returns>
    public static async Task<DpsHost> StartAsync(FakeFirmwareHost? dcs, string pluginDirectory, Action<Settings>? configure = null, bool register = true, bool asRoot = false,
        bool privileged = false, int? userId = null, Action<string>? changeSettingsFile = null)
    {
        string directory = Path.Combine(Path.GetTempPath(), "dsf-dps-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Path.Combine(directory, "apparmor.d"));
        System.IO.Directory.CreateDirectory(pluginDirectory);

        // Like the packages install /opt/dsf/conf/plugins.json and apparmor.conf: nobody else may write them or their directory, whatever the umask is
        const UnixFileMode SettingsMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        string confDirectory = Path.Combine(directory, "conf");
        System.IO.Directory.CreateDirectory(confDirectory);
        File.SetUnixFileMode(confDirectory, SettingsMode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        string settingsFile = Path.Combine(confDirectory, "plugins.json");
        File.WriteAllText(settingsFile, "{}");
        File.SetUnixFileMode(settingsFile, SettingsMode);
        string template = Path.Combine(confDirectory, "apparmor.conf");
        File.Copy(ShippedFile("pkg/common/duetpluginservice/opt/dsf/conf/apparmor.conf"), template);
        File.SetUnixFileMode(template, SettingsMode);

        DcsBridge? bridge = (dcs is not null) ? DcsBridge.Start(dcs, asRoot) : null;
        Settings settings = new()
        {
            LogLevel = LogLevel.Trace,
            SocketPath = bridge?.SocketPath ?? Path.Combine(directory, "missing.sock"),
            PluginDirectory = pluginDirectory,
            AppArmorParser = FakeTool.Create(directory, "apparmor_parser"),
            AppArmorTemplate = template,
            AppArmorProfileDirectory = Path.Combine(directory, "apparmor.d"),
            PreinstallPackageCommand = FakeTool.Create(directory, "apt-update"),
            InstallPackageCommand = FakeTool.Create(directory, "apt-install"),
            InstallPythonPackageCommand = FakeTool.Create(directory, "pipInstall2.py"),
            InstallLocalPackageCommand = FakeTool.Create(directory, "dpkg-install"),
            UninstallLocalPackageCommand = FakeTool.Create(directory, "dpkg-remove"),
            SystemdRunCommand = FakeTool.Create(directory, "systemd-run"),
            CheckUnitCommand = FakeTool.Create(directory, "systemctl-check"),
            MaskUnitCommand = FakeTool.Create(directory, "systemctl-mask"),
            UnmaskUnitCommand = FakeTool.Create(directory, "systemctl-unmask"),
            PackageUnitDirectories = [Path.Combine(directory, "units")],
            MaskedUnitsDirectory = Path.Combine(directory, "masked"),
            AppArmorExecCommand = FakeAppArmorExec.Create(directory)
        };
        configure?.Invoke(settings);
        changeSettingsFile?.Invoke(settingsFile);

        // Program.cs checks the settings file before it reads it
        ServicePrivileges privileges = ((userId is null) ? new ServicePrivileges { IsPrivileged = privileged } : new ServicePrivileges { IsPrivileged = privileged, UserId = userId.Value })
            .ForSettingsFile(settingsFile);

        DpsLog log = new();
        ServiceCollection services = new();
        services
            .AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(log))
            .AddSingleton(Options.Create(settings))
            .AddSingleton<IHostApplicationLifetime, ApplicationLifetime>()
            // Program.cs:94-102
            .AddSingleton<CommandFactory>()
            .AddSingleton(privileges)
            .AddSingleton<IPermissionManager, AppArmorPermissionManager>()
            .AddSingleton<PluginStore>()
            .AddHostedService<PluginService>()
            .AddSingleton<PluginServiceConnection>()
            .AddHostedService<CommandService>();

        DpsHost host = new(services.BuildServiceProvider(), log, directory, settings, bridge);
        try
        {
            using CancellationTokenSource cts = new(FakeFirmwareHost.DefaultTimeout);
            foreach (IHostedService service in host._provider.GetServices<IHostedService>())
            {
                if (service is CommandService && !register)
                {
                    continue;
                }
                await service.StartAsync(cts.Token);
                host._startedServices.Add(service);
            }
            host.Lifetime.NotifyStarted();

            if (register)
            {
                // CommandService.StartAsync returns once the connection is established, the processor of DCS registers the service right after
                while (!DcsPluginService.IsConnected(asRoot) && !host.Lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    await Task.Delay(5, cts.Token);
                }
            }
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
        return host;
    }

    /// <summary>
    /// Get the path of a file in the repository
    /// </summary>
    /// <param name="relativePath">Path relative to the repository root</param>
    /// <returns>Absolute path</returns>
    public static string ShippedFile(string relativePath)
    {
        for (DirectoryInfo? dir = new(TestContext.CurrentContext.TestDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new FileNotFoundException($"{relativePath} not found above {TestContext.CurrentContext.TestDirectory}");
    }

    /// <summary>
    /// Path of the AppArmor profile of a plugin, as AppArmorPermissionManager and StartPlugin build it
    /// </summary>
    /// <param name="pluginId">Plugin identifier</param>
    /// <returns>Profile path</returns>
    public string ProfilePath(string pluginId) => Path.Combine(Settings.AppArmorProfileDirectory, $"dsf.{pluginId}");

    /// <summary>
    /// Write a plugin manifest and the plugin executable to the plugin directory, like a completed installation leaves them behind,
    /// optionally with an AppArmor profile, which the root service would have written. Nobody but the user of the test may write the files,
    /// like the root service installs them, so the root service may start a plugin with SuperUser from them (RootPluginFiles)
    /// </summary>
    /// <param name="plugin">Plugin manifest</param>
    /// <param name="script">Shell script to use as the SBC executable or null for none</param>
    /// <param name="profile">Whether to write the AppArmor profile</param>
    /// <returns>Path of the executable or null</returns>
    public string? WritePlugin(Plugin plugin, string? script = null, bool profile = true)
    {
        const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        string pluginBase = Path.Combine(Settings.PluginDirectory, plugin.Id);
        System.IO.Directory.CreateDirectory(Path.Combine(pluginBase, "dsf"), DirectoryMode);
        string? executable = null;
        if (script is not null && plugin.SbcExecutable is not null)
        {
            executable = Path.Combine(pluginBase, "dsf", plugin.SbcExecutable);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(executable)!, DirectoryMode);
            File.WriteAllText(executable, "#!/bin/sh\n" + script + "\n");
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        string manifestFile = Path.Combine(Settings.PluginDirectory, plugin.Id + ".json");
        File.WriteAllText(manifestFile, JsonSerializer.Serialize(plugin, ObjectModelContext.Default.Plugin));
        File.SetUnixFileMode(manifestFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        if (profile)
        {
            File.WriteAllText(ProfilePath(plugin.Id), "# profile of " + plugin.Id);
        }
        return executable;
    }

    /// <summary>
    /// Add a plugin to the plugin store, like PluginService.StartAsync does for an installed plugin
    /// </summary>
    /// <param name="plugin">Plugin to add</param>
    public async Task AddToStoreAsync(Plugin plugin)
    {
        using (await Store.LockAsync(CancellationToken.None))
        {
            Store.Plugins.Add(plugin);
        }
    }

    /// <summary>
    /// Get a plugin from the store
    /// </summary>
    /// <param name="id">Plugin identifier</param>
    /// <returns>Plugin or null</returns>
    public async Task<Plugin?> GetPluginAsync(string id)
    {
        using (await Store.LockAsync(CancellationToken.None))
        {
            return Store.Plugins.FirstOrDefault(plugin => plugin.Id == id);
        }
    }

    /// <summary>
    /// Wait for a condition, checked every 10 ms
    /// </summary>
    /// <param name="condition">Condition to wait for</param>
    /// <param name="timeout">Timeout or null for the default timeout</param>
    /// <returns>True if the condition became true in time</returns>
    public static async Task<bool> WaitForAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        DateTime end = DateTime.UtcNow + (timeout ?? FakeFirmwareHost.DefaultTimeout);
        while (DateTime.UtcNow < end)
        {
            if (await condition())
            {
                return true;
            }
            await Task.Delay(10);
        }
        return await condition();
    }

    private bool _disposed;

    /// <summary>
    /// Stop DPS like the generic host does (services in reverse order), the bridge to DCS and delete the temporary directory
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        Lifetime.StopApplication();
        using (CancellationTokenSource cts = new(FakeFirmwareHost.DefaultTimeout))
        {
            for (int i = _startedServices.Count - 1; i >= 0; i--)
            {
                try
                {
                    await _startedServices[i].StopAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // Stopping took too long, carry on with the next one
                }
            }
        }
        Lifetime.NotifyStopped();

        // Kill what may be left of the plugin processes
        using (await Store.LockAsync(CancellationToken.None))
        {
            foreach (System.Diagnostics.Process process in Store.Processes.Values)
            {
                try
                {
                    process.Kill(true);
                }
                catch (InvalidOperationException)
                {
                    // Already gone
                }
            }
        }
        await _provider.DisposeAsync();

        if (Bridge is not null)
        {
            await Bridge.DisposeAsync();
        }
        try
        {
            System.IO.Directory.Delete(Directory, true);
        }
        catch (IOException)
        {
            // Left behind in the temporary directory
        }
    }
}

/// <summary>
/// Log of DPS
/// </summary>
public sealed class DpsLog : ILoggerProvider
{
    /// <summary>
    /// Log entry
    /// </summary>
    /// <param name="Category">Logger category</param>
    /// <param name="Level">Log level</param>
    /// <param name="Message">Formatted message</param>
    /// <param name="Exception">Logged exception</param>
    public sealed record Entry(string Category, LogLevel Level, string Message, Exception? Exception)
    {
        /// <inheritdoc />
        public override string ToString() => $"[{Level}] {Category}: {Message}" + ((Exception is not null) ? $" {Exception}" : string.Empty);
    }

    private readonly ConcurrentQueue<Entry> _entries = new();

    /// <summary>
    /// Entries so far
    /// </summary>
    public IReadOnlyList<Entry> Entries => [.. _entries];

    /// <summary>
    /// Check if a message containing the given text was logged
    /// </summary>
    /// <param name="text">Text to look for</param>
    /// <returns>Whether it was logged</returns>
    public bool Contains(string text) => _entries.Any(entry => entry.Message.Contains(text));

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    /// <inheritdoc />
    public void Dispose() { }

    private sealed class Logger(DpsLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            log._entries.Enqueue(new Entry(category, logLevel, formatter(state, exception), exception));
            TestContext.Progress.WriteLine($"DPS [{logLevel}] {category}: {formatter(state, exception)}" + ((exception is not null) ? $" {exception.Message}" : string.Empty));
        }
    }
}

/// <summary>
/// Shell script that stands in for an external program of DPS (apparmor_parser, apt, dpkg, pipInstall2.py). It appends its arguments to
/// &lt;tool&gt;.calls and the value of DEBIAN_FRONTEND to &lt;tool&gt;.env and exits with the code in &lt;tool&gt;.exit (0 if there is none)
/// </summary>
public static class FakeTool
{
    /// <summary>
    /// Create a fake tool
    /// </summary>
    /// <param name="directory">Directory to create it in</param>
    /// <param name="name">Name of the tool</param>
    /// <returns>Path of the tool</returns>
    public static string Create(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, "#!/bin/sh\nprintf '%s\\n' \"$*\" >> \"$0.calls\"\nprintf '%s\\n' \"$DEBIAN_FRONTEND\" >> \"$0.env\"\nif [ -f \"$0.exit\" ]; then exit $(cat \"$0.exit\"); fi\nexit 0\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary>
    /// Arguments of each call so far
    /// </summary>
    /// <param name="path">Path of the tool</param>
    /// <returns>One line per call</returns>
    public static string[] Calls(string path) => File.Exists(path + ".calls") ? File.ReadAllLines(path + ".calls") : [];

    /// <summary>
    /// Value of DEBIAN_FRONTEND in each call so far
    /// </summary>
    /// <param name="path">Path of the tool</param>
    /// <returns>One line per call</returns>
    public static string[] Environment(string path) => File.Exists(path + ".env") ? File.ReadAllLines(path + ".env") : [];

    /// <summary>
    /// Set the exit code of the tool
    /// </summary>
    /// <param name="path">Path of the tool</param>
    /// <param name="exitCode">Exit code</param>
    public static void SetExitCode(string path, int exitCode) => File.WriteAllText(path + ".exit", exitCode.ToString());
}

/// <summary>
/// Shell script that stands in for aa-exec (Settings.AppArmorExecCommand), because a regular user cannot load or enter AppArmor profiles. It appends its
/// arguments to aa-exec.calls like a <see cref="FakeTool"/>, passes the profile of -p in AA_EXEC_PROFILE to what it executes and executes the command
/// after -- in its place, like aa-exec does after it has set the profile for the next exec (apparmor package, man aa-exec(1)). Any other option fails
/// </summary>
public static class FakeAppArmorExec
{
    /// <summary>
    /// Environment variable that holds the profile the command was started with
    /// </summary>
    public const string ProfileVariable = "AA_EXEC_PROFILE";

    /// <summary>
    /// Create the fake aa-exec
    /// </summary>
    /// <param name="directory">Directory to create it in</param>
    /// <returns>Path of the tool</returns>
    public static string Create(string directory)
    {
        string path = Path.Combine(directory, "aa-exec");
        File.WriteAllText(path, "#!/bin/sh\nprintf '%s\\n' \"$*\" >> \"$0.calls\"\nwhile [ \"$#\" -gt 0 ]; do\n  case \"$1\" in\n" +
            $"    -p) {ProfileVariable}=\"$2\"; export {ProfileVariable}; shift 2;;\n    --) shift; break;;\n    *) echo \"aa-exec: unexpected option $1\" >&2; exit 64;;\n" +
            "  esac\ndone\nexec \"$@\"\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}

/// <summary>
/// Plugin package (ZIP file) as DWC uploads it
/// </summary>
public static class PluginPackage
{
    /// <summary>
    /// Create a plugin package
    /// </summary>
    /// <param name="path">Path of the ZIP file</param>
    /// <param name="manifest">Content of plugin.json or null for none</param>
    /// <param name="files">Entries other than plugin.json with their content</param>
    /// <returns>Path of the ZIP file</returns>
    public static string Create(string path, string? manifest, params (string Name, string Content)[] files)
    {
        File.Delete(path);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        if (manifest is not null)
        {
            using StreamWriter writer = new(archive.CreateEntry("plugin.json").Open());
            writer.Write(manifest);
        }
        foreach ((string name, string content) in files)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            if (!name.EndsWith('/'))
            {
                using StreamWriter writer = new(entry.Open());
                writer.Write(content);
            }
        }
        return path;
    }
}
