using DuetAPI.ObjectModel;
using DuetAPI.Utility;
using DuetAPIClient;
using DuetPluginService.PermissionManagers;
using DuetSharedLibrary;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DuetPluginService.IPC;

/// <summary>
/// Implementation of the <see cref="DuetAPI.Commands.InstallPlugin"/> command
/// </summary>
/// <param name="permissionManager">Permission manager</param>
/// <param name="pluginStore">Plugin store</param>
/// <param name="privileges">Privileges of this service</param>
/// <param name="loggerFactory">Logger factory</param>
/// <param name="settings">Application settings</param>
public sealed class InstallPlugin(IPermissionManager permissionManager, PluginStore pluginStore, ServicePrivileges privileges, ILoggerFactory loggerFactory, IOptions<Settings> settings) : DuetAPI.Commands.InstallPlugin
{
    private readonly Settings _settings = settings.Value;

    /// <summary>
    /// Install or upgrade a plugin
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Asynchronous task</returns>
    /// <exception cref="ArgumentException">Plugin installation failed</exception>
    [UnsupportedOSPlatform("windows")]
    public override async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        // Extract the plugin manifest
        using ZipArchive zipArchive = ZipFile.OpenRead(PluginFile);
        Plugin plugin = await ExtractManifest(zipArchive);
        ILogger logger = loggerFactory.CreateLogger($"Plugin {plugin.Id}");

        // Obtain virtual SD path
        string sdPath;
        using (CommandConnection connection = new())
        {
            await connection.ConnectAsync(_settings.SocketPath, cancellationToken);
            sdPath = await connection.ResolvePathAsync("0:/", cancellationToken);
        }

        if (privileges.IsPrivileged)
        {
            // Run preinstall routine if needed
            if (plugin.SbcPackageDependencies.Count > 0 && !string.IsNullOrEmpty(_settings.PreinstallPackageCommand))
            {
                privileges.CheckSettings();
                logger.LogInformation("Running preinstall command");
                using Process process = Process.Start(_settings.PreinstallPackageCommand, _settings.PreinstallPackageArguments);
                await process.WaitForExitAsync(cancellationToken);
            }

            // Mask only units that do not exist yet, before the package scripts can enable or start them.
            // The record lists the units masked by this plugin so that upgrades and uninstalls leave other masks alone
            string maskRecord = Path.Combine(_settings.MaskedUnitsDirectory, $"{plugin.Id}.masked");
            if (plugin.SbcMaskedUnits.Count > 0 || File.Exists(maskRecord))
            {
                // The unit commands run as root and root writes the record, so they must come from settings that nobody else may change
                privileges.CheckSettings();
            }
            List<string> maskedUnits = File.Exists(maskRecord) ? [.. await File.ReadAllLinesAsync(maskRecord, cancellationToken)] : [];
            int previouslyMasked = maskedUnits.Count;
            List<string> newPackages = [];
            if (plugin.SbcPackageDependencies.Count > 0)
            {
                // So do the package commands and the record of the packages
                privileges.CheckSettings();
            }
            try
            {
                foreach (string unit in plugin.SbcMaskedUnits)
                {
                    if (maskedUnits.Contains(unit))
                    {
                        continue;
                    }

                    bool maskedByOtherPlugin = IsUnitMaskedByOtherPlugin(_settings, plugin.Id, unit);
                    if (!maskedByOtherPlugin && await RunUnitCommandAsync(_settings.CheckUnitCommand, _settings.CheckUnitArguments, unit, cancellationToken) == 0)
                    {
                        logger.LogInformation("Not masking unit {Unit} because it exists already", unit);
                    }
                    else
                    {
                        logger.LogInformation("Masking unit {Unit}", unit);
                        if (!maskedByOtherPlugin && await RunUnitCommandAsync(_settings.MaskUnitCommand, _settings.MaskUnitArguments, unit, cancellationToken) != 0)
                        {
                            throw new ArgumentException($"Failed to mask unit {unit}");
                        }
                        maskedUnits.Add(unit);
                        Directory.CreateDirectory(_settings.MaskedUnitsDirectory);
                        await File.WriteAllLinesAsync(maskRecord, maskedUnits, cancellationToken);
                    }
                }

                // Install plugin dependencies
                foreach (string package in plugin.SbcPackageDependencies)
                {
                    bool isNew = await RunPackageCommandAsync(_settings, _settings.CheckPackageCommand, _settings.CheckPackageArguments, package, true, cancellationToken) != 0;
                    logger.LogInformation("Installing package {Package}", package);
                    await InstallPackage(package, cancellationToken);
                    if (isNew)
                    {
                        newPackages.Add(package);
                    }
                }

                // The record lists the packages this plugin brought along so that they can be removed with it
                if (newPackages.Count > 0)
                {
                    string packageRecord = Path.Combine(_settings.MaskedUnitsDirectory, $"{plugin.Id}.packages");
                    Directory.CreateDirectory(_settings.MaskedUnitsDirectory);
                    await File.WriteAllLinesAsync(packageRecord, File.Exists(packageRecord) ? (await File.ReadAllLinesAsync(packageRecord, cancellationToken)).Union(newPackages) : newPackages, cancellationToken);
                }
            }
            catch
            {
                // Packages have to go before their units are unmasked, else a retry finds the units and does not mask them. The token may be cancelled already
                await UninstallPackagesAsync(_settings, newPackages, logger);

                // Units masked for an installation that did not complete must not stay masked
                foreach (string unit in maskedUnits.Skip(previouslyMasked))
                {
                    if (IsUnitMaskedByOtherPlugin(_settings, plugin.Id, unit))
                    {
                        logger.LogInformation("Unit {Unit} remains masked for another plugin", unit);
                    }
                    else
                    {
                        logger.LogInformation("Unmasking unit {Unit}", unit);
                        await RunUnitCommandAsync(_settings.UnmaskUnitCommand, _settings.UnmaskUnitArguments, unit, CancellationToken.None);
                    }
                }
                maskedUnits.RemoveRange(previouslyMasked, maskedUnits.Count - previouslyMasked);
                if (maskedUnits.Count > 0)
                {
                    await File.WriteAllLinesAsync(maskRecord, maskedUnits, CancellationToken.None);
                }
                else if (File.Exists(maskRecord))
                {
                    File.Delete(maskRecord);
                }
                throw;
            }

            // Release masked units that no installed package provides or that the plugin no longer lists
            foreach (string unit in maskedUnits.ToArray())
            {
                if (!plugin.SbcMaskedUnits.Contains(unit) || !_settings.PackageUnitDirectories.Any(directory => File.Exists(Path.Combine(directory, unit))))
                {
                    if (IsUnitMaskedByOtherPlugin(_settings, plugin.Id, unit))
                    {
                        logger.LogInformation("Unit {Unit} remains masked for another plugin", unit);
                    }
                    else
                    {
                        logger.LogInformation("Unmasking unit {Unit}", unit);
                        if (await RunUnitCommandAsync(_settings.UnmaskUnitCommand, _settings.UnmaskUnitArguments, unit, cancellationToken) != 0)
                        {
                            throw new ArgumentException($"Failed to unmask unit {unit}");
                        }
                    }
                    maskedUnits.Remove(unit);
                }
            }

            if (maskedUnits.Count > 0)
            {
                await File.WriteAllLinesAsync(maskRecord, maskedUnits, cancellationToken);
            }
            else if (File.Exists(maskRecord))
            {
                File.Delete(maskRecord);
            }

            // Apply security profile for this plugin unless it gets root permissions anyway
            if (!plugin.SbcPermissions.HasFlag(SbcPermissions.SuperUser) && !_settings.DisableAppArmor)
            {

                // Install security profile
                await permissionManager.InstallProfileAsync(plugin, settings.Value.PluginDirectory, sdPath, cancellationToken);
                logger.LogInformation("Security profile installed");
            }
        }

        // The service that runs a plugin installs its files in the plugin directory and its manifest, so the files of a plugin with super-user permissions
        // belong to root and the root service starts it only from files nobody else may change (StartPlugin). The files on the virtual SD card and the links
        // to the web files belong to the dsf user, so that they can be edited like the other files there
        bool installsPluginDirectory = plugin.SbcPermissions.HasFlag(SbcPermissions.SuperUser) == privileges.IsPrivileged;
        bool installsSdFiles = !privileges.IsPrivileged;
        if (installsPluginDirectory)
        {
            // The root service installs the files of a root plugin in the plugin directory of its settings
            privileges.CheckSettings();
        }
        if (installsPluginDirectory || installsSdFiles)
        {
            // The files of the root service must not be writable by others, whatever the umask is
            UnixFileMode? fileMode = privileges.IsPrivileged ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead : null;
            UnixFileMode directoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            UnixFileMode executableMode = UnixFileMode.UserWrite | UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                (privileges.IsPrivileged ? UnixFileMode.None : UnixFileMode.GroupWrite);
            void CreateDirectory(string directory)
            {
                logger.LogDebug("Creating new directory {Directory}", directory);
                if (privileges.IsPrivileged)
                {
                    Directory.CreateDirectory(directory, directoryMode);
                }
                else
                {
                    Directory.CreateDirectory(directory);
                }
            }

            // The checks of the paths below resolve symlinks, but the plugin directory is their base, so it must not be a symlink itself
            string pluginBase = Path.Combine(settings.Value.PluginDirectory, plugin.Id);
            if (installsPluginDirectory && new DirectoryInfo(pluginBase).LinkTarget is not null)
            {
                throw new ArgumentException($"Refusing to install plugin {plugin.Id}: {pluginBase} is a symlink");
            }

            // Delete old files. The root service also deletes an old installation that others may change, it would not start the plugin from there
            if (installsPluginDirectory && Directory.Exists(pluginBase) && (!Upgrade || (privileges.IsPrivileged && !FileExtensions.IsProtected(pluginBase, privileges.UserId))))
            {
                try
                {
                    logger.LogWarning("Deleting previous installation directory");
                    Directory.Delete(pluginBase, true);
                }
                catch
                {
                    logger.LogError("Failed to remove previous installation directory {Directory}", pluginBase);
                    throw new ArgumentException($"Failed to remove previous installation directory {pluginBase}");
                }
            }

            // Clear file lists, they are assigned during the installation
            plugin.DsfFiles.Clear();
            plugin.DwcFiles.Clear();
            plugin.SdFiles.Clear();
            logger.LogInformation("Installing files");

            // Register the plugin before it is installed so that a failed installation can be rolled back via its file lists
            using (await pluginStore.LockAsync(cancellationToken))
            {
                pluginStore.Plugins.Add(plugin);
            }

            // Make plugin directory
            if (installsPluginDirectory && !Directory.Exists(pluginBase))
            {
                CreateDirectory(pluginBase);
            }

            // Install new plugin files
            string architecture = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm => "arm",
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                Architecture.X64 => "x86_64",
                _ => "unknown"
            };

            foreach (ZipArchiveEntry entry in zipArchive.Entries)
            {
                // Ignore plugin.json, it will be written when this archive has been extracted
                // Also ignore directories, they are automatically created below
                if (entry.FullName == "plugin.json" || entry.FullName.EndsWith('/'))
                {
                    continue;
                }

                string fileName;
                string allowedBase;
                bool installsEntry;
                if (entry.FullName.StartsWith("dsf/"))
                {
                    // Put DSF plugin files into <PluginDirectory>/<PluginName>/dsf
                    fileName = Path.Combine(pluginBase, entry.FullName);
                    allowedBase = pluginBase;
                    installsEntry = installsPluginDirectory;
                    plugin.DsfFiles.Add(entry.FullName[4..]);
                }
                else if (entry.FullName.StartsWith("dwc/"))
                {
                    // Put DWC plugin files into <PluginDirectory>/<PluginName>/dwc
                    fileName = Path.Combine(pluginBase, entry.FullName);
                    allowedBase = pluginBase;
                    installsEntry = installsPluginDirectory;
                    plugin.DwcFiles.Add(entry.FullName[4..]);
                }
                else if (entry.FullName.StartsWith("sd/"))
                {
                    // Put SD files into 0:/
                    fileName = Path.Combine(sdPath, entry.FullName[3..]);
                    allowedBase = sdPath;
                    installsEntry = installsSdFiles;
                    plugin.SdFiles.Add(entry.FullName[3..]);
                }
                else
                {
                    // Skip other files
                    if (installsPluginDirectory)
                    {
                        logger.LogWarning("Skipping installation of file {File}", entry.FullName);
                    }
                    continue;
                }

                // Guard against zip-slip: a malicious archive could use '..' segments or absolute paths in entry names
                // to escape the plugin directory and overwrite files elsewhere, and a plugin may have left symlinked directories in its own directory
                if (!Path.IsInside(fileName, allowedBase))
                {
                    throw new ArgumentException($"Refusing to install entry {entry.FullName}: path escapes plugin directory");
                }
                if (!installsEntry)
                {
                    continue;
                }

                // Make sure the parent directory exists
                string parentDirectory = Path.GetDirectoryName(fileName)!;
                if (!Directory.Exists(parentDirectory))
                {
                    CreateDirectory(parentDirectory);
                }

                // Extract the file
                if (File.Exists(fileName) && plugin.SbcConfigFiles.Any(file => fileName == Path.Combine(sdPath, "sys", file) || fileName == Path.Combine(sdPath, file)))
                {
                    logger.LogDebug("Not overwriting config file {File}", entry.FullName);
                }
                else
                {
                    // Replace what is there instead of writing through it, it may be a symlink that leads elsewhere.
                    // CreateNew does not follow a symlink that shows up in the meantime either
                    logger.LogDebug("Extracting {CompressedFile} to {File}", entry.FullName, fileName);
                    File.Delete(fileName);
                    await using FileStream fileStream = new(fileName, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = fileMode });
                    await using Stream zipFileStream = entry.Open();
                    await zipFileStream.CopyToAsync(fileStream);

                    // Make program binaries executable
                    if (!string.IsNullOrEmpty(plugin.SbcExecutable) &&
                        (entry.FullName == "dsf/" + plugin.SbcExecutable || entry.FullName == $"dsf/{architecture}/{plugin.SbcExecutable}" ||
                            plugin.SbcExtraExecutables.Any(executable => (entry.FullName == "dsf/" + executable) || (entry.FullName == $"dsf/{architecture}/{executable}"))))
                    {
                        logger.LogDebug("Changing mode of {File} to {Mode}", fileName, executableMode);
                        File.SetUnixFileMode(fileStream.SafeFileHandle, executableMode);
                    }
                }
            }

            // Retrieve the SBC executable
            if (installsPluginDirectory && !string.IsNullOrEmpty(plugin.SbcExecutable))
            {
                string sbcExecutable = Path.Combine(pluginBase, "dsf", architecture, plugin.SbcExecutable);
                if (!File.Exists(sbcExecutable))
                {
                    sbcExecutable = Path.Combine(pluginBase, "dsf", plugin.SbcExecutable);
                }

                if (!File.Exists(sbcExecutable))
                {
                    throw new ArgumentException($"SBC executable {plugin.SbcExecutable} not found");
                }
            }

            // Install the web files. Try to use a symlink or copy the files if that failed
            string wwwDirectory = Path.Combine(sdPath, "www");
            foreach (string dwcFile in installsSdFiles ? plugin.DwcFiles : [])
            {
                string pluginWwwPath = Path.Combine(pluginBase, "dwc", dwcFile);
                string installWwwPath = Path.Combine(wwwDirectory, dwcFile);
                if (!Path.IsInside(installWwwPath, wwwDirectory))
                {
                    throw new ArgumentException($"Refusing to install entry dwc/{dwcFile}: path escapes web directory");
                }

                // Create parent directory first
                string directory = Path.GetDirectoryName(installWwwPath)!;
                if (!Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // Remove any left-over file that may be blocking the path before creating a new one.
                // Path.Exists (unlike File.Exists) returns true for dead symlinks too
                if (Path.Exists(installWwwPath))
                {
                    File.Delete(installWwwPath);
                }

                // Attempt to symlink or copy the file. The web files of a root plugin are installed by the root service after this
                try
                {
                    logger.LogDebug("Trying to create symlink {SourceFile} -> {File}", pluginWwwPath, installWwwPath);
                    File.CreateSymbolicLink(installWwwPath, pluginWwwPath);
                }
                catch (IOException e)
                {
                    logger.LogWarning(e, "Failed to create symlink to web directory, trying to copy web file instead...");
                    File.Copy(pluginWwwPath, installWwwPath, true);
                }
            }

            if (installsPluginDirectory)
            {
                // Install refreshed plugin manifest
                logger.LogDebug("Installing plugin manifest");
                string manifestFilename = Path.Combine(settings.Value.PluginDirectory, $"{plugin.Id}.json");
                File.Delete(manifestFilename);
                await using (FileStream manifestFile = new(manifestFilename, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = fileMode }))
                {
                    await JsonSerializer.SerializeAsync(manifestFile, plugin, ObjectModelContext.Default.Plugin);
                }

                // Install Python packages. Because we're using a venv, this must happen after all other installation steps
                if (plugin.SbcPythonDependencies.Count > 0)
                {
                    logger.LogDebug("Installing Python dependencies");
                    await InstallPythonPackages(plugin, cancellationToken);
                }
            }
        }

        // Plugin installed. A service that installed files has registered it before, so that a failed installation can be rolled back
        if (!installsPluginDirectory && !installsSdFiles)
        {
            using (await pluginStore.LockAsync(cancellationToken))
            {
                pluginStore.Plugins.Add(plugin);
            }
        }

        // Done
        logger.LogInformation("Plugin installed");
    }

    /// <summary>
    /// Extract, parse, and verify the plugin manifest
    /// </summary>
    /// <param name="zipArchive">ZIP archive containing the plugin files</param>
    /// <returns>Plugin manifest</returns>
    /// <exception cref="ArgumentException">Plugin is incompatible</exception>
    private static async Task<Plugin> ExtractManifest(ZipArchive zipArchive)
    {
        // Extract the plugin manifest
        ZipArchiveEntry? manifestFile = zipArchive.GetEntry("plugin.json") ?? throw new ArgumentException("plugin.json not found in the ZIP file");
        Plugin plugin = new();
        await using (Stream manifestStream = manifestFile.Open())
        {
            using JsonDocument manifestJson = await JsonDocument.ParseAsync(manifestStream);
            plugin.UpdateFromJson(manifestJson.RootElement, false);
        }
        plugin.Pid = -1;
        PluginManifestCheck.Check(plugin, null);

        // All OK
        return plugin;
    }

    /// <summary>
    /// Global lock for installing system packages
    /// </summary>
    private static readonly AsyncLock _packageLock = new();

    /// <summary>
    /// Install a Linux package
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <param name="package">Name of the package to install</param>
    private async Task InstallPackage(string package, CancellationToken cancellationToken)
    {
        if (!privileges.IsPrivileged)
        {
            throw new ArgumentException("Cannot install packages as regular user");
        }
        privileges.CheckSettings();

        using (await _packageLock.LockAsync(cancellationToken))
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = _settings.InstallPackageCommand,
                Arguments = _settings.InstallPackageArguments.Replace("{package}", package)
            };
            foreach (var kv in _settings.InstallPackageEnvironment)
            {
                startInfo.EnvironmentVariables[kv.Key] = kv.Value;
            }

            using Process? process = Process.Start(startInfo);
            if (process is not null)
            {
                await process.WaitForExitAsync(cancellationToken);
                if (process.ExitCode != 0)
                {
                    throw new ArgumentException($"Failed to install package {package}, package manager exited with code {process.ExitCode}");
                }
            }
        }
    }

    /// <summary>
    /// Run a package manager command
    /// </summary>
    /// <param name="settings">Settings of the plugin service</param>
    /// <param name="command">Command to run</param>
    /// <param name="arguments">Command-line arguments with a {package} placeholder</param>
    /// <param name="package">Name of the package</param>
    /// <param name="discardOutput">Whether the output of the command is kept out of the log</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Exit code of the command</returns>
    private static async Task<int> RunPackageCommandAsync(Settings settings, string command, string arguments, string package, bool discardOutput, CancellationToken cancellationToken)
    {
        using (await _packageLock.LockAsync(cancellationToken))
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = command,
                Arguments = arguments.Replace("{package}", package),
                RedirectStandardOutput = discardOutput,
                RedirectStandardError = discardOutput
            };
            foreach (var kv in settings.InstallPackageEnvironment)
            {
                startInfo.EnvironmentVariables[kv.Key] = kv.Value;
            }

            using Process process = Process.Start(startInfo)!;
            if (discardOutput)
            {
                await Task.WhenAll(process.StandardOutput.ReadToEndAsync(cancellationToken), process.StandardError.ReadToEndAsync(cancellationToken));
            }
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode;
        }
    }

    /// <summary>
    /// Remove packages that a plugin brought along
    /// </summary>
    /// <param name="settings">Settings of the plugin service</param>
    /// <param name="packages">Packages that were not present before the plugin was installed</param>
    /// <param name="logger">Logger of the plugin</param>
    /// <returns>Asynchronous task</returns>
    internal static async Task UninstallPackagesAsync(Settings settings, List<string> packages, ILogger logger)
    {
        foreach (string package in packages)
        {
            logger.LogInformation("Removing package {Package}", package);
            if (await RunPackageCommandAsync(settings, settings.UninstallPackageCommand, settings.UninstallPackageArguments, package, false, CancellationToken.None) != 0)
            {
                logger.LogWarning("Failed to remove package {Package}", package);
            }
        }
    }

    /// <summary>
    /// Run a systemd unit command
    /// </summary>
    /// <param name="command">Command to run</param>
    /// <param name="arguments">Command-line arguments with a {unit} placeholder</param>
    /// <param name="unit">Name of the unit</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Exit code of the command</returns>
    internal static async Task<int> RunUnitCommandAsync(string command, string arguments, string unit, CancellationToken cancellationToken)
    {
        using Process process = Process.Start(command, arguments.Replace("{unit}", unit));
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    /// <summary>
    /// Check if another plugin has recorded a systemd unit as masked by it
    /// </summary>
    /// <param name="settings">Settings of the plugin service</param>
    /// <param name="pluginId">Identifier of the plugin asking</param>
    /// <param name="unit">Name of the unit</param>
    /// <returns>True if another plugin relies on the unit being masked</returns>
    internal static bool IsUnitMaskedByOtherPlugin(Settings settings, string pluginId, string unit)
    {
        return Directory.Exists(settings.MaskedUnitsDirectory) && Directory.EnumerateFiles(settings.MaskedUnitsDirectory, "*.masked").Any(file => Path.GetFileNameWithoutExtension(file) != pluginId && File.ReadLines(file).Contains(unit));
    }

    /// <summary>
    /// Install the Python packages of a plugin in its virtual environment
    /// </summary>
    /// <param name="plugin">Plugin</param>
    private async Task InstallPythonPackages(Plugin plugin, CancellationToken cancellationToken)
    {
        // The venv belongs to the service that runs the plugin
        if (plugin.SbcPermissions.HasFlag(SbcPermissions.SuperUser) != privileges.IsPrivileged)
        {
            throw new ArgumentException(privileges.IsPrivileged ? "Cannot install Python packages of a regular plugin as root" : "Cannot install Python packages of a root plugin as regular user");
        }
        privileges.CheckSettings();

        using (await _packageLock.LockAsync(cancellationToken))
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = _settings.InstallPythonPackageCommand,
                Arguments = _settings.InstallPythonPackageArguments
                    .Replace("{manifestFile}", Path.Combine(settings.Value.PluginDirectory, plugin.Id + ".json"))
                    .Replace("{pluginPath}", Path.Combine(settings.Value.PluginDirectory, plugin.Id))
            };
            foreach (var kv in _settings.InstallPackageEnvironment)
            {
                startInfo.EnvironmentVariables[kv.Key] = kv.Value;
            }

            using Process? process = Process.Start(startInfo);
            if (process is not null)
            {
                try
                {
                    await process.WaitForExitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (!process.HasExited)
                {
                    try
                    {
                        // The installer only cleans up after itself and marks the venv as incomplete if it gets SIGTERM
                        process.Terminate();

                        // Do not link this CTS to the main CTS because we are shutting down at this point
                        using CancellationTokenSource timeoutCts = new(_settings.StopTimeout);
                        await process.WaitForExitAsync(timeoutCts.Token);
                    }
                    catch (Exception e) when (e is OperationCanceledException or IOException)
                    {
                        process.Kill(true);
                    }
                    throw;
                }

                if (process.ExitCode != 0)
                {
                    throw new ArgumentException($"Failed to install packages for plugin {plugin.Id}, package manager exited with code {process.ExitCode}");
                }
            }
        }
    }
}
