using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetAPI.Utility;
using NUnit.Framework;

namespace UnitTests.Plugins;

using File = System.IO.File;

/// <summary>
/// Code paths of the DuetPluginService instance that runs as root (duetpluginservice-root.service): DPS takes them when
/// <see cref="DuetPluginService.ServicePrivileges.IsPrivileged"/> is set, here while the test runs as regular user. apparmor_parser, apt, dpkg, the Python
/// installer and systemd-run are <see cref="FakeTool"/> scripts, so nothing reaches the package manager or the kernel
/// </summary>
[TestFixture]
public class DpsRootService : DpsTestBase
{
    private string Package(string manifest, params (string Name, string Content)[] files) => PluginPackage.Create(OutsidePath("plugin.zip"), manifest, files);

    private static string Manifest(string id, Action<JsonObject>? configure = null)
    {
        JsonObject manifest = new() { ["id"] = id, ["name"] = id, ["version"] = "1.0.0" };
        configure?.Invoke(manifest);
        return manifest.ToJsonString();
    }

    private async Task InstallAsync(string package)
    {
        DuetPluginService.IPC.InstallPlugin command = Dps!.Create<DuetPluginService.IPC.InstallPlugin>();
        command.PluginFile = package;
        await command.ExecuteAsync();
    }

    private async Task UninstallAsync(string id)
    {
        DuetPluginService.IPC.UninstallPlugin command = Dps!.Create<DuetPluginService.IPC.UninstallPlugin>();
        command.Plugin = id;
        await command.ExecuteAsync();
    }

    private async Task StartAsync(string id)
    {
        DuetPluginService.IPC.StartPlugin command = Dps!.Create<DuetPluginService.IPC.StartPlugin>();
        command.Plugin = id;
        await command.ExecuteAsync();
    }

    private async Task StopAsync(string id)
    {
        DuetPluginService.IPC.StopPlugin command = Dps!.Create<DuetPluginService.IPC.StopPlugin>();
        command.Plugin = id;
        await command.ExecuteAsync();
    }

    /// <summary>
    /// Replace a fake tool by one that also records the value of DSF_TEST_FRONTEND. The test process may have DEBIAN_FRONTEND already, which
    /// EnvironmentVariables.Add (InstallPlugin.cs:485, :551) refuses, so the tests pass their own variable via InstallPackageEnvironment
    /// </summary>
    private static string EnvironmentTool(string path)
    {
        File.WriteAllText(path, "#!/bin/sh\nprintf '%s\\n' \"$*\" >> \"$0.calls\"\nprintf '%s\\n' \"$DSF_TEST_FRONTEND\" >> \"$0.env\"\nif [ -f \"$0.exit\" ]; then exit $(cat \"$0.exit\"); fi\nexit 0\n");
        return path;
    }

    private Task StartRootDpsAsync(Action<DuetPluginService.Settings>? configure = null) => StartDpsAsync(settings =>
    {
        settings.InstallPackageEnvironment = new() { ["DSF_TEST_FRONTEND"] = "noninteractive" };
        EnvironmentTool(settings.PreinstallPackageCommand);
        EnvironmentTool(settings.InstallPackageCommand);
        configure?.Invoke(settings);
    }, register: false, privileged: true);

    [Test]
    public async Task PackagesAndProfileAreInstalledByTheRootService()
    {
        // InstallPlugin.cs:56-176: the preinstall command once, then each package with InstallPackageEnvironment, then the profile
        await StartRootDpsAsync();
        await InstallAsync(Package(Manifest("Confined", manifest =>
        {
            manifest["sbcExecutable"] = "confined";
            manifest["sbcPermissions"] = new JsonArray("readGCodes");
            manifest["sbcPackageDependencies"] = new JsonArray("nano", "git");
            manifest["sbcPythonDependencies"] = new JsonArray("requests");
        }), ("dsf/confined", "binary"), ("sd/macros/confined.g", "M117")));

        Assert.That(FakeTool.Calls(Dps!.Settings.PreinstallPackageCommand), Is.EqualTo(new[] { "update" }));
        Assert.That(FakeTool.Calls(Dps.Settings.InstallPackageCommand), Is.EqualTo(new[] { "install -y nano", "install -y git" }));
        Assert.That(FakeTool.Environment(Dps.Settings.InstallPackageCommand), Is.EqualTo(new[] { "noninteractive", "noninteractive" }));
        Assert.That(File.ReadAllText(Dps.ProfilePath("Confined")), Does.Contain($"  {Path.Combine(SdDirectory, "gcodes")}/** r,"));
        Assert.That(FakeTool.Calls(Dps.Settings.AppArmorParser), Is.EqualTo(new[] { $"-r {Dps.ProfilePath("Confined")}" }));
        Assert.That(Dps.Log.Contains("Security profile installed"), Is.True);

        // The files, the manifest and the Python packages are up to the regular service (InstallPlugin.cs:178-420), the root service only registers the plugin
        Assert.That(Directory.Exists(Path.Combine(PluginDirectory, "Confined")), Is.False);
        Assert.That(File.Exists(Path.Combine(PluginDirectory, "Confined.json")), Is.False);
        Assert.That(File.Exists(Path.Combine(SdDirectory, "macros/confined.g")), Is.False);
        Assert.That(FakeTool.Calls(Dps.Settings.InstallPythonPackageCommand), Is.Empty);
        Assert.That(await Dps.GetPluginAsync("Confined"), Is.Not.Null);
    }

    [Test]
    public async Task UnitsAreMaskedForThePackagesAndUnmaskedOnUninstall()
    {
        // The root service masks a listed unit that does not exist yet before it installs the packages, records it, and unmasks it on uninstall
        await StartRootDpsAsync();
        FakeTool.SetExitCode(Dps!.Settings.CheckUnitCommand, 1);
        Directory.CreateDirectory(Dps.Settings.PackageUnitDirectories[0]);
        File.WriteAllText(Path.Combine(Dps.Settings.PackageUnitDirectories[0], "daemon.service"), "[Unit]\n");
        await InstallAsync(Package(Manifest("Masking", manifest =>
        {
            manifest["sbcExecutable"] = "masking";
            manifest["sbcPackageDependencies"] = new JsonArray("daemon");
            manifest["sbcMaskedUnits"] = new JsonArray("daemon.service");
        }), ("dsf/masking", "binary")));

        string maskRecord = Path.Combine(Dps.Settings.MaskedUnitsDirectory, "Masking.masked");
        Assert.That(FakeTool.Calls(Dps.Settings.CheckUnitCommand), Is.EqualTo(new[] { "list-unit-files --no-legend daemon.service" }));
        Assert.That(FakeTool.Calls(Dps.Settings.MaskUnitCommand), Is.EqualTo(new[] { "mask daemon.service" }));
        Assert.That(FakeTool.Calls(Dps.Settings.InstallPackageCommand), Is.EqualTo(new[] { "install -y daemon" }));
        Assert.That(File.ReadAllLines(maskRecord), Is.EqualTo(new[] { "daemon.service" }));

        await UninstallAsync("Masking");
        Assert.That(FakeTool.Calls(Dps.Settings.UnmaskUnitCommand), Is.EqualTo(new[] { "unmask daemon.service" }));
        Assert.That(File.Exists(maskRecord), Is.False);
    }

    [Test]
    public async Task NoPreinstallCommandWithoutPackages()
    {
        await StartRootDpsAsync();
        await InstallAsync(Package(Manifest("NoPackages"), ("dsf/file", "x")));
        Assert.That(FakeTool.Calls(Dps!.Settings.PreinstallPackageCommand), Is.Empty);
        Assert.That(FakeTool.Calls(Dps.Settings.InstallPackageCommand), Is.Empty);
        Assert.That(File.Exists(Dps.ProfilePath("NoPackages")), Is.True);
    }

    [Test]
    public async Task RootPluginsGetNoProfile()
    {
        // "Apply security profile for this plugin unless it gets root permissions anyway" (InstallPlugin.cs:168-175)
        await StartRootDpsAsync();
        await InstallAsync(Package(Manifest("Root", manifest => manifest["sbcPermissions"] = new JsonArray("superUser")), ("dsf/root", "x")));
        Assert.That(File.Exists(Dps!.ProfilePath("Root")), Is.False);
        Assert.That(FakeTool.Calls(Dps.Settings.AppArmorParser), Is.Empty);
        Assert.That(await Dps.GetPluginAsync("Root"), Is.Not.Null);
    }

    [Test]
    public async Task NoProfileWhenAppArmorIsDisabled()
    {
        await StartRootDpsAsync(settings => settings.DisableAppArmor = true);
        await InstallAsync(Package(Manifest("Unconfined"), ("dsf/file", "x")));
        Assert.That(File.Exists(Dps!.ProfilePath("Unconfined")), Is.False);
        Assert.That(FakeTool.Calls(Dps.Settings.AppArmorParser), Is.Empty);
    }

    [Test]
    public async Task FailingPackageInstallationIsReported()
    {
        // InstallPlugin.cs:492-495
        await StartRootDpsAsync();
        FakeTool.SetExitCode(Dps!.Settings.InstallPackageCommand, 100);
        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () =>
            await InstallAsync(Package(Manifest("NoPackage", manifest => manifest["sbcPackageDependencies"] = new JsonArray("missing")), ("dsf/file", "x")))))!;
        Assert.That(e.Message, Is.EqualTo("Failed to install package missing, package manager exited with code 100"));
        Assert.That(File.Exists(Dps.ProfilePath("NoPackage")), Is.False);
        Assert.That(await Dps.GetPluginAsync("NoPackage"), Is.Null);
    }

    [Test]
    public async Task ProfileThatCannotBeLoadedIsRemoved()
    {
        // AppArmorPermissionManager.cs:169-177: StartPlugin checks only that the profile exists, so a profile that the kernel refused must not stay
        await StartRootDpsAsync();
        FakeTool.SetExitCode(Dps!.Settings.AppArmorParser, 1);
        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await InstallAsync(Package(Manifest("Refused"), ("dsf/file", "x")))))!;
        Assert.That(e.Message, Is.EqualTo("Failed to load AppArmor profile for plugin Refused (apparmor_parser exited with code 1)"));
        Assert.That(File.Exists(Dps.ProfilePath("Refused")), Is.False);
        Assert.That(await Dps.GetPluginAsync("Refused"), Is.Null);
    }

    [Test]
    public async Task MissingProfilesAreRegeneratedAtStart()
    {
        // PluginService.cs:86-136: the DSF package removes the dsf.* profiles on upgrade, the root service writes the missing ones again at start
        Directory.CreateDirectory(PluginDirectory);
        File.WriteAllText(Path.Combine(PluginDirectory, "Missing.json"), "{\"id\":\"Missing\",\"name\":\"Missing\",\"sbcPermissions\":[\"readMacros\"]}");
        File.WriteAllText(Path.Combine(PluginDirectory, "Present.json"), "{\"id\":\"Present\",\"name\":\"Present\"}");
        File.WriteAllText(Path.Combine(PluginDirectory, "Root.json"), "{\"id\":\"Root\",\"name\":\"Root\",\"sbcPermissions\":[\"superUser\"]}");
        string? present = null;
        await StartDpsAsync(settings =>
        {
            present = Path.Combine(settings.AppArmorProfileDirectory, "dsf.Present");
            File.WriteAllText(present, "# kept");
        }, register: false, privileged: true);

        Assert.That(File.ReadAllText(Dps!.ProfilePath("Missing")), Does.Contain($"  {Path.Combine(SdDirectory, "macros")}/** r,"));
        Assert.That(File.ReadAllText(present!), Is.EqualTo("# kept"));
        Assert.That(File.Exists(Dps.ProfilePath("Root")), Is.False);
        Assert.That(FakeTool.Calls(Dps.Settings.AppArmorParser), Is.EqualTo(new[] { $"-r {Dps.ProfilePath("Missing")}" }));
        Assert.That(Dps.Log.Contains("Regenerated AppArmor profile for plugin Missing"), Is.True);

        // 0:/ was resolved through DCS
        Assert.That(Dps.Bridge!.Modes, Is.EqualTo(new[] { DuetAPI.Connection.ConnectionMode.Command }));
    }

    [Test]
    public async Task ProfileRegenerationGoesOnAfterAFailure()
    {
        // PluginService.cs:129-134: StartPlugin refuses the plugin whose profile is still missing, the other plugins get theirs
        File.WriteAllText(Path.Combine(PluginDirectory, "First.json"), "{\"id\":\"First\",\"name\":\"First\"}");
        File.WriteAllText(Path.Combine(PluginDirectory, "Second.json"), "{\"id\":\"Second\",\"name\":\"Second\"}");
        await StartDpsAsync(settings => FakeTool.SetExitCode(settings.AppArmorParser, 1), register: false, privileged: true);
        Assert.That(Dps!.Log.Contains("Failed to regenerate AppArmor profile for plugin First"), Is.True);
        Assert.That(Dps.Log.Contains("Failed to regenerate AppArmor profile for plugin Second"), Is.True);
        Assert.That(File.Exists(Dps.ProfilePath("First")) || File.Exists(Dps.ProfilePath("Second")), Is.False);
        Assert.That(Dps.Store.Plugins, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ProfileRegenerationIsSkippedWithoutDcs()
    {
        // PluginService.cs:109-120
        File.WriteAllText(Path.Combine(PluginDirectory, "Waiting.json"), "{\"id\":\"Waiting\",\"name\":\"Waiting\"}");
        await using DpsHost dps = await DpsHost.StartAsync(null, PluginDirectory, register: false, privileged: true);
        Assert.That(dps.Log.Contains("Could not resolve SD path; skipping AppArmor profile regeneration"), Is.True);
        Assert.That(File.Exists(dps.ProfilePath("Waiting")), Is.False);
        Assert.That(dps.Store.Plugins, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ProfilesAreNotRegeneratedByTheRegularServiceOrWithoutAppArmor()
    {
        File.WriteAllText(Path.Combine(PluginDirectory, "Plain.json"), "{\"id\":\"Plain\",\"name\":\"Plain\"}");
        await using (DpsHost regular = await DpsHost.StartAsync(Dcs, PluginDirectory, register: false))
        {
            Assert.That(FakeTool.Calls(regular.Settings.AppArmorParser), Is.Empty);
            Assert.That(regular.Bridge!.Modes, Is.Empty);
        }
        await using DpsHost disabled = await DpsHost.StartAsync(Dcs, PluginDirectory, settings => settings.DisableAppArmor = true, register: false, privileged: true);
        Assert.That(FakeTool.Calls(disabled.Settings.AppArmorParser), Is.Empty);
        Assert.That(File.Exists(disabled.ProfilePath("Plain")), Is.False);
    }

    [Test]
    public async Task RootPluginIsStartedAndStoppedByTheRootService()
    {
        // StartPlugin.cs: the root service starts the plugins with SuperUser, without AppArmor profile, if DCS has root plugin support
        await StartDpsAsync(register: false, privileged: true);
        await EnableRootPluginSupportAsync();
        Plugin plugin = new() { Id = "Root", Name = "Root", SbcExecutable = "plugin.sh", SbcPermissions = SbcPermissions.SuperUser, Pid = -1 };
        Dps!.WritePlugin(plugin, "echo root\nexec sleep 30", profile: false);
        await Dps.AddToStoreAsync(plugin);
        await AddToDcsAsync(plugin);

        await StartAsync("Root");
        int pid = Dps.Store.Processes["Root"].Id;
        Assert.That((await GetFromDcsAsync("Root"))!.Pid, Is.EqualTo(pid));
        Assert.That(await WaitForDcsMessageAsync("[Root]: root"), Is.True);
        Assert.That(FakeTool.Calls(Dps.Settings.AppArmorExecCommand), Is.Empty, "A plugin with SuperUser has no profile to start in");

        await StopAsync("Root");
        Assert.That(Dps.Log.Contains("Process stopped by SIGTERM"), Is.True);
        Assert.That(await DpsHost.WaitForAsync(async () => (await GetFromDcsAsync("Root"))!.Pid == -1), Is.True);
    }

    private const UnixFileMode RootFile = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode RootDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
    private const UnixFileMode RootExecutable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;

    [Test]
    public async Task RootServiceInstallsTheFilesOfRootPlugins()
    {
        // The root service installs the plugin directory and the manifest of a plugin with SuperUser, with modes that let nobody else write them
        // whatever the umask is. The SD files and the links to the web files are up to the regular service (InstallPlugin.cs)
        await StartRootDpsAsync();
        await InstallAsync(Package(Manifest("Root", manifest =>
        {
            manifest["sbcExecutable"] = "root";
            manifest["sbcExtraExecutables"] = new JsonArray("tool");
            manifest["sbcPermissions"] = new JsonArray("superUser");
            manifest["sbcPythonDependencies"] = new JsonArray("requests");
        }), ("dsf/root", "#!/bin/sh\nexec sleep 30\n"), ("dsf/tool", "tool"), ("dsf/sub/data.txt", "data"), ("dwc/Root.js", "js"), ("sd/macros/root.g", "M117")));

        string pluginBase = Path.Combine(PluginDirectory, "Root");
        Assert.That(File.GetUnixFileMode(Path.Combine(pluginBase, "dsf/root")), Is.EqualTo(RootExecutable));
        Assert.That(File.GetUnixFileMode(Path.Combine(pluginBase, "dsf/tool")), Is.EqualTo(RootExecutable));
        Assert.That(File.GetUnixFileMode(Path.Combine(pluginBase, "dsf/sub/data.txt")), Is.EqualTo(RootFile));
        Assert.That(File.GetUnixFileMode(Path.Combine(pluginBase, "dwc/Root.js")), Is.EqualTo(RootFile));
        Assert.That(File.GetUnixFileMode(Path.Combine(PluginDirectory, "Root.json")), Is.EqualTo(RootFile));
        foreach (string directory in new[] { pluginBase, Path.Combine(pluginBase, "dsf"), Path.Combine(pluginBase, "dsf/sub"), Path.Combine(pluginBase, "dwc") })
        {
            Assert.That(File.GetUnixFileMode(directory), Is.EqualTo(RootDirectory), directory);
        }
        Assert.That(File.Exists(Path.Combine(SdDirectory, "macros/root.g")), Is.False);
        Assert.That(Path.Exists(Path.Combine(SdDirectory, "www/Root.js")), Is.False);

        // The venv belongs to the root service as well, the installer runs after the manifest has been written
        Assert.That(FakeTool.Calls(Dps!.Settings.InstallPythonPackageCommand), Is.EqualTo(new[] { $"-m {Path.Combine(PluginDirectory, "Root.json")} -p {pluginBase}" }));
        Plugin plugin = (await Dps.GetPluginAsync("Root"))!;
        Assert.That(plugin.DsfFiles, Is.EquivalentTo(new[] { "root", "tool", "sub/data.txt" }));
        Assert.That(plugin.SdFiles, Is.EqualTo(new[] { "macros/root.g" }));
    }

    /// <summary>
    /// SU6 (design/open-findings.md): the Python packages of a plugin with SuperUser fail after the root service has registered it, masked its unit and
    /// written its plugin directory and manifest (InstallPlugin.cs:69-101, :237-241, :404-418). The rollback that DCS sends to the root service as well
    /// (DuetControlServer/Commands/Plugins/InstallPlugin.cs:170-199) removes all of it, as an uninstallation does (UninstallPlugin.cs)
    /// </summary>
    [Test]
    public async Task FailedInstallationOfARootPluginIsRolledBack()
    {
        await StartRootDpsAsync();
        FakeTool.SetExitCode(Dps!.Settings.CheckUnitCommand, 1);
        FakeTool.SetExitCode(Dps.Settings.InstallPythonPackageCommand, 1);
        Directory.CreateDirectory(Dps.Settings.PackageUnitDirectories[0]);
        File.WriteAllText(Path.Combine(Dps.Settings.PackageUnitDirectories[0], "daemon.service"), "[Unit]\n");
        string package = Package(Manifest("Root", manifest =>
        {
            manifest["sbcExecutable"] = "root";
            manifest["sbcPermissions"] = new JsonArray("superUser");
            manifest["sbcPythonDependencies"] = new JsonArray("requests");
            manifest["sbcMaskedUnits"] = new JsonArray("daemon.service");
        }), ("dsf/root", "#!/bin/sh\nexec sleep 30\n"), ("sd/macros/root.g", "M117"));
        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await InstallAsync(package)))!;
        Assert.That(e.Message, Is.EqualTo("Failed to install packages for plugin Root, package manager exited with code 1"));

        // What the root service has left behind
        string pluginBase = Path.Combine(PluginDirectory, "Root");
        string manifestFile = Path.Combine(PluginDirectory, "Root.json");
        string maskRecord = Path.Combine(Dps.Settings.MaskedUnitsDirectory, "Root.masked");
        Assert.That(await Dps.GetPluginAsync("Root"), Is.Not.Null);
        Assert.That(File.Exists(manifestFile), Is.True);
        Assert.That(File.Exists(Path.Combine(pluginBase, "dsf/root")), Is.True);
        Assert.That(File.ReadAllLines(maskRecord), Is.EqualTo(new[] { "daemon.service" }));

        DuetPluginService.IPC.UninstallPlugin rollback = Dps.Create<DuetPluginService.IPC.UninstallPlugin>();
        rollback.Plugin = "Root";
        rollback.ForRollback = true;
        await rollback.ExecuteAsync();
        Assert.That(await Dps.GetPluginAsync("Root"), Is.Null);
        Assert.That(File.Exists(manifestFile), Is.False);
        Assert.That(Directory.Exists(pluginBase), Is.False);
        Assert.That(FakeTool.Calls(Dps.Settings.UnmaskUnitCommand), Is.EqualTo(new[] { "unmask daemon.service" }));
        Assert.That(File.Exists(maskRecord), Is.False);
    }

    [Test]
    public async Task InstalledRootPluginIsStarted()
    {
        await StartRootDpsAsync();
        await EnableRootPluginSupportAsync();
        await InstallAsync(Package(Manifest("Installed", manifest =>
        {
            manifest["sbcExecutable"] = "root";
            manifest["sbcPermissions"] = new JsonArray("superUser");
        }), ("dsf/root", "#!/bin/sh\nexec sleep 30\n")));
        await AddToDcsAsync((await Dps!.GetPluginAsync("Installed"))!);
        await StartAsync("Installed");
        Assert.That(Dps.Store.Processes.ContainsKey("Installed"), Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task UpgradeReplacesARootPluginDirectoryThatOthersMayChange(bool othersMayChange)
    {
        // An upgrade keeps the plugin directory, unless the root service would not start the plugin from it, e.g. after an installation by the regular
        // service of an older version
        await StartRootDpsAsync();
        string pluginBase = Path.Combine(PluginDirectory, "Old");
        Directory.CreateDirectory(pluginBase, othersMayChange ? RootDirectory | UnixFileMode.GroupWrite : RootDirectory);
        File.SetUnixFileMode(pluginBase, othersMayChange ? RootDirectory | UnixFileMode.GroupWrite : RootDirectory);
        File.WriteAllText(Path.Combine(pluginBase, "custom"), "written by the plugin");

        DuetPluginService.IPC.InstallPlugin command = Dps!.Create<DuetPluginService.IPC.InstallPlugin>();
        command.PluginFile = Package(Manifest("Old", manifest => manifest["sbcPermissions"] = new JsonArray("superUser")), ("dsf/new", "new"));
        command.Upgrade = true;
        await command.ExecuteAsync();

        Assert.That(File.Exists(Path.Combine(pluginBase, "custom")), Is.EqualTo(!othersMayChange));
        Assert.That(File.GetUnixFileMode(pluginBase), Is.EqualTo(RootDirectory));
        Assert.That(File.Exists(Path.Combine(pluginBase, "dsf/new")), Is.True);
    }

    /// <summary>
    /// Ways in which others than the root service could change what a plugin with SuperUser runs. The plugin directory belongs to the dsf user
    /// </summary>
    private static readonly (string Description, Action<string, string> Change)[] Tampering =
    [
        ("executable writable by the group", (pluginBase, manifest) => File.SetUnixFileMode(Path.Combine(pluginBase, "dsf/plugin.sh"), RootExecutable | UnixFileMode.GroupWrite)),
        ("dsf directory writable by others", (pluginBase, manifest) => File.SetUnixFileMode(Path.Combine(pluginBase, "dsf"), RootDirectory | UnixFileMode.OtherWrite)),
        ("plugin directory writable by the group", (pluginBase, manifest) => File.SetUnixFileMode(pluginBase, RootDirectory | UnixFileMode.GroupWrite)),
        ("manifest writable by others", (pluginBase, manifest) => File.SetUnixFileMode(manifest, RootFile | UnixFileMode.OtherWrite)),
        ("dsf directory replaced by a symlink", (pluginBase, manifest) =>
        {
            string elsewhere = Path.Combine(Path.GetDirectoryName(pluginBase)!, "Elsewhere");
            Directory.Move(Path.Combine(pluginBase, "dsf"), elsewhere);
            Directory.CreateSymbolicLink(Path.Combine(pluginBase, "dsf"), elsewhere);
        }),
        ("dsf directory replaced by a symlink inside the plugin directory", (pluginBase, manifest) =>
        {
            Directory.Move(Path.Combine(pluginBase, "dsf"), Path.Combine(pluginBase, "real"));
            Directory.CreateSymbolicLink(Path.Combine(pluginBase, "dsf"), Path.Combine(pluginBase, "real"));
        }),
        ("venv writable by the group", (pluginBase, manifest) =>
        {
            Directory.CreateDirectory(Path.Combine(pluginBase, "venv/bin"), RootDirectory);
            File.SetUnixFileMode(Path.Combine(pluginBase, "venv/bin"), RootDirectory | UnixFileMode.GroupWrite);
        })
    ];

    private static readonly string[] TamperingCases = [.. Tampering.Select(item => item.Description)];

    [TestCaseSource(nameof(TamperingCases))]
    public async Task RootPluginIsStartedOnlyFromFilesNobodyElseMayChange(string description)
    {
        // RootPluginFiles.CheckStart checks the manifest and each entry from the plugin directory down to the executable, and the venv of a Python plugin
        await StartDpsAsync(register: false, privileged: true);
        await EnableRootPluginSupportAsync();
        Plugin plugin = new() { Id = "Root", Name = "Root", SbcExecutable = "plugin.sh", SbcPermissions = SbcPermissions.SuperUser, Pid = -1 };
        if (description.StartsWith("venv"))
        {
            plugin.SbcPythonDependencies.Add("requests");
        }
        Dps!.WritePlugin(plugin, "exec sleep 30", profile: false);
        await Dps.AddToStoreAsync(plugin);
        await AddToDcsAsync(plugin);
        Tampering.Single(item => item.Description == description).Change(Path.Combine(PluginDirectory, "Root"), Path.Combine(PluginDirectory, "Root.json"));

        // A symlinked dsf directory that leads out of the plugin directory is refused for every plugin before (StartPlugin.cs)
        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await StartAsync("Root")))!;
        Assert.That(e.Message, Does.Match("^Refusing to start plugin Root: .* may be changed by others than the root service$|^Refusing to launch plugin Root: executable .* is outside of its directory$"));
        Assert.That(Dps.Store.Processes, Is.Empty);
    }

    [Test]
    public async Task RootPluginOfAnotherUserIsNotStarted()
    {
        // The files must belong to the user of the root service (root), here DPS assumes another user ID than the one of the test
        await StartDpsAsync(register: false, privileged: true, userId: DuetSharedLibrary.ProcessHelpers.GetEffectiveUserID() + 1);
        await EnableRootPluginSupportAsync();
        Plugin plugin = new() { Id = "Foreign", Name = "Foreign", SbcExecutable = "plugin.sh", SbcPermissions = SbcPermissions.SuperUser, Pid = -1 };
        Dps!.WritePlugin(plugin, "exec sleep 30", profile: false);
        await Dps.AddToStoreAsync(plugin);
        await AddToDcsAsync(plugin);
        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await StartAsync("Foreign")))!;
        Assert.That(e.Message, Is.EqualTo($"Refusing to start plugin Foreign: {PluginDirectory} must belong to the root service and have the sticky bit (root:dsf 1775), " +
            "else others may rename the files of root plugins"));
    }

    /// <summary>
    /// The owner of a sticky directory may rename or remove every entry in it, and without the sticky bit everybody with write permission may. So the root
    /// service needs the plugin directory to belong to it and to have the sticky bit (root:dsf 1775), else the dsf user could swap the files of a root plugin
    /// between their check and their use
    /// </summary>
    [TestCase(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute, Description = "775 without sticky bit")]
    [TestCase(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute | UnixFileMode.StickyBit, Description = "1777, writable by others")]
    public async Task RootPluginsNeedAProtectedPluginDirectory(UnixFileMode mode)
    {
        Plugin plugin = new() { Id = "Unsafe", Name = "Unsafe", SbcExecutable = "plugin.sh", SbcPermissions = SbcPermissions.SuperUser, Pid = -1 };
        await StartDpsAsync(register: false, privileged: true);
        await EnableRootPluginSupportAsync();
        Dps!.WritePlugin(plugin, "exec sleep 30", profile: false);
        await Dps.AddToStoreAsync(plugin);
        await AddToDcsAsync(plugin);
        File.SetUnixFileMode(PluginDirectory, mode);
        string error = $"{PluginDirectory} must belong to the root service and have the sticky bit (root:dsf 1775), else others may rename the files of root plugins";

        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await StartAsync("Unsafe")))!;
        Assert.That(e.Message, Is.EqualTo($"Refusing to start plugin Unsafe: {error}"));

        // The manifest is not loaded either, while a regular plugin is
        File.WriteAllText(Path.Combine(PluginDirectory, "Regular.json"), "{\"id\":\"Regular\",\"name\":\"Regular\"}");
        await using DpsHost restarted = await DpsHost.StartAsync(Dcs, PluginDirectory, settings => settings.DisableAppArmor = true, register: false, privileged: true);
        Assert.That(restarted.Store.Plugins.ConvertAll(item => item.Id), Is.EqualTo(new[] { "Regular" }));
        Assert.That(restarted.Log.Contains($"Skipping plugin manifest Unsafe.json: {error}"), Is.True);
    }

    [Test]
    public async Task RootManifestThatOthersMayChangeIsNotLoaded()
    {
        // PluginService and ReloadPlugin of the root service load the manifest of a plugin with SuperUser only if nobody else may change it,
        // the regular service does not start such plugins and loads them as before
        File.WriteAllText(Path.Combine(PluginDirectory, "Shared.json"), "{\"id\":\"Shared\",\"name\":\"Shared\",\"sbcPermissions\":[\"superUser\"]}");
        File.SetUnixFileMode(Path.Combine(PluginDirectory, "Shared.json"), RootFile | UnixFileMode.GroupWrite);
        File.WriteAllText(Path.Combine(PluginDirectory, "Target.json"), "{\"id\":\"Linked\",\"name\":\"Linked\",\"sbcPermissions\":[\"superUser\"]}");
        File.SetUnixFileMode(Path.Combine(PluginDirectory, "Target.json"), RootFile);
        File.CreateSymbolicLink(Path.Combine(PluginDirectory, "Linked.json"), Path.Combine(PluginDirectory, "Target.json"));
        File.WriteAllText(Path.Combine(PluginDirectory, "Regular.json"), "{\"id\":\"Regular\",\"name\":\"Regular\"}");
        File.SetUnixFileMode(Path.Combine(PluginDirectory, "Regular.json"), RootFile | UnixFileMode.GroupWrite);
        await StartDpsAsync(register: false, privileged: true, configure: settings => settings.DisableAppArmor = true);

        Assert.That(Dps!.Store.Plugins.ConvertAll(item => item.Id), Is.EquivalentTo(new[] { "Regular", "Linked" }), "Target.json is protected and loaded as Linked");
        Assert.That(Dps.Log.Contains($"Skipping plugin manifest Shared.json: {Path.Combine(PluginDirectory, "Shared.json")} may be changed by others than the root service, the plugin must be installed again"), Is.True);
        Assert.That(Dps.Log.Contains("Skipping plugin manifest Linked.json"), Is.True, "A symlink is refused");

        DuetPluginService.IPC.ReloadPlugin reload = Dps.Create<DuetPluginService.IPC.ReloadPlugin>();
        reload.Plugin = "Shared";
        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await reload.ExecuteAsync()))!;
        Assert.That(e.Message, Does.EndWith("may be changed by others than the root service, the plugin must be installed again"));

        await using DpsHost regular = await DpsHost.StartAsync(Dcs, PluginDirectory, register: false);
        Assert.That(regular.Store.Plugins.ConvertAll(item => item.Id), Does.Contain("Shared"));
    }

    [Test]
    public async Task RootPluginIsNotStartedWithoutRootPluginSupportInDcs()
    {
        // DCS refuses to send StartPlugin then, the root service asks DCS for sbc.dsf.rootPluginSupport again before it starts a root plugin
        await StartDpsAsync(register: false, privileged: true);
        Plugin plugin = new() { Id = "Root", Name = "Root", SbcExecutable = "plugin.sh", SbcPermissions = SbcPermissions.SuperUser, Pid = -1 };
        Dps!.WritePlugin(plugin, "exec sleep 30", profile: false);
        await Dps.AddToStoreAsync(plugin);
        await AddToDcsAsync(plugin);

        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await StartAsync("Root")))!;
        Assert.That(e.Message, Is.EqualTo("Plugins with super-user permissions are not allowed"));
        Assert.That(Dps.Store.Processes, Is.Empty);
        Assert.That(plugin.Pid, Is.EqualTo(-1));
    }

    [Test]
    public async Task DuetPiManagementPluginIsStartedWithRootPluginSupport() => await StartDuetPiManagementPluginAsync(asPackage: false);

    [Test]
    public async Task DuetPiManagementPluginOfItsPackageIsStartedWithoutRootPluginSupport() => await StartDuetPiManagementPluginAsync(asPackage: true);

    [Test]
    public async Task RootPluginInstalledViaApiNeedsRootPluginSupport()
    {
        // The manifest that the root service writes at installation has write permission for its owner, so it is no manifest of a system package
        await StartRootDpsAsync();
        await InstallAsync(Package(Manifest("ViaApi", manifest =>
        {
            manifest["sbcExecutable"] = "root";
            manifest["sbcPermissions"] = new JsonArray("superUser");
        }), ("dsf/root", "#!/bin/sh\nexec sleep 30\n")));
        await AddToDcsAsync((await Dps!.GetPluginAsync("ViaApi"))!);
        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await StartAsync("ViaApi")))!;
        Assert.That(e.Message, Is.EqualTo("Plugins with super-user permissions are not allowed"));
    }

    /// <summary>
    /// Start DuetPiManagementPlugin with the manifest that its package ships. Its postinst script makes the manifest root:dsf 440 and the plugin directory
    /// root:root without write permission for group and others (pkg/deb/duetpimanagementplugin/DEBIAN/postinst), here with the user of the test as owner.
    /// A read-only manifest that nobody else may change marks a plugin of a system package (PluginManifestCheck.IsInstalledByPackage), which may run without
    /// root plugin support
    /// </summary>
    private async Task StartDuetPiManagementPluginAsync(bool asPackage)
    {
        string manifest = File.ReadAllText(DpsHost.ShippedFile("pkg/common/duetpimanagementplugin/opt/dsf/plugins/DuetPiManagementPlugin.json"))
            .Replace("DSFVER", DuetSharedLibrary.VersionHelper.GetVersion());
        string manifestFile = Path.Combine(PluginDirectory, "DuetPiManagementPlugin.json");
        File.WriteAllText(manifestFile, manifest);
        File.SetUnixFileMode(manifestFile, asPackage ? UnixFileMode.UserRead | UnixFileMode.GroupRead : RootFile);
        string executable = Path.Combine(PluginDirectory, "DuetPiManagementPlugin", "dsf", "DuetPiManagementPlugin");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!, RootDirectory);
        File.WriteAllText(executable, "#!/bin/sh\nexec sleep 30\n");
        File.SetUnixFileMode(executable, RootDirectory);
        await StartDpsAsync(register: false, privileged: true);
        if (!asPackage)
        {
            await EnableRootPluginSupportAsync();
        }
        Plugin plugin = (await Dps!.GetPluginAsync("DuetPiManagementPlugin"))!;
        await AddToDcsAsync(plugin);

        await StartAsync("DuetPiManagementPlugin");
        Assert.That((await GetFromDcsAsync("DuetPiManagementPlugin"))!.Pid, Is.EqualTo(Dps.Store.Processes["DuetPiManagementPlugin"].Id));
        await StopAsync("DuetPiManagementPlugin");
        Assert.That(await DpsHost.WaitForAsync(async () => (await GetFromDcsAsync("DuetPiManagementPlugin"))!.Pid == -1), Is.True);
    }

    [Test]
    public async Task RegularPluginsAreLeftToTheRegularService()
    {
        // StartPlugin.cs:57-61, StopPlugin.cs:50-54
        await StartDpsAsync(register: false, privileged: true);
        Plugin plugin = new() { Id = "Regular", Name = "Regular", SbcExecutable = "plugin.sh", Pid = -1 };
        Dps!.WritePlugin(plugin, "exec sleep 30");
        await Dps.AddToStoreAsync(plugin);
        InvalidOperationException e = (await Assert.ThrowsAsync<InvalidOperationException>(async () => await StartAsync("Regular")))!;
        Assert.That(e.Message, Is.EqualTo("Wrong plugin service to start this plugin"));
        e = (await Assert.ThrowsAsync<InvalidOperationException>(async () => await StopAsync("Regular")))!;
        Assert.That(e.Message, Is.EqualTo("Wrong plugin service to start this plugin"));
        Assert.That(Dps.Store.Processes, Is.Empty);

        ArgumentException unknown = (await Assert.ThrowsAsync<ArgumentException>(async () => await StartAsync("Unknown")))!;
        Assert.That(unknown.Message, Is.EqualTo("Plugin Unknown not found by root service"));
    }

    [Test]
    public async Task RootServiceUninstallsTheFilesOfRootPlugins()
    {
        // The root service removes the manifest and the plugin directory of a plugin with SuperUser, the SD files are up to the regular service (UninstallPlugin.cs)
        await StartDpsAsync(register: false, privileged: true);
        Plugin plugin = new() { Id = "RootFiles", Name = "RootFiles", SbcExecutable = "root", SbcPermissions = SbcPermissions.SuperUser, Pid = -1 };
        plugin.DsfFiles.Add("root");
        plugin.SdFiles.Add("macros/root.g");
        Dps!.WritePlugin(plugin, "exit 0", profile: false);
        File.WriteAllText(Path.Combine(SdDirectory, "macros/root.g"), "M117");
        await Dps.AddToStoreAsync(plugin);

        await UninstallAsync("RootFiles");
        Assert.That(File.Exists(Path.Combine(PluginDirectory, "RootFiles.json")), Is.False);
        Assert.That(Directory.Exists(Path.Combine(PluginDirectory, "RootFiles")), Is.False);
        Assert.That(File.Exists(Path.Combine(SdDirectory, "macros/root.g")), Is.True);
        Assert.That(FakeTool.Calls(Dps.Settings.AppArmorParser), Is.Empty, "A root plugin has no profile to remove");
        Assert.That(await Dps.GetPluginAsync("RootFiles"), Is.Null);
    }

    [Test]
    public async Task RootServiceRemovesOnlyTheProfileOfRegularPlugins()
    {
        // UninstallPlugin.cs:220-224
        await StartDpsAsync(register: false, privileged: true);
        Plugin plugin = new() { Id = "Confined", Name = "Confined", SbcExecutable = "confined", Pid = -1 };
        plugin.DsfFiles.Add("confined");
        Dps!.WritePlugin(plugin, "exit 0");
        await Dps.AddToStoreAsync(plugin);

        await UninstallAsync("Confined");
        Assert.That(File.Exists(Dps.ProfilePath("Confined")), Is.False);
        Assert.That(FakeTool.Calls(Dps.Settings.AppArmorParser), Is.EqualTo(new[] { $"-R {Dps.ProfilePath("Confined")}" }));
        Assert.That(File.Exists(Path.Combine(PluginDirectory, "Confined.json")), Is.True, "The files are up to the regular service");
        Assert.That(File.Exists(Path.Combine(PluginDirectory, "Confined/dsf/confined")), Is.True);
        Assert.That(await Dps.GetPluginAsync("Confined"), Is.Null);
    }

    [Test]
    public async Task SystemPackageIsInstalledInATransientUnit()
    {
        // InstallSystemPackage.cs:105-133: a single package is passed to dpkg in the transient unit dsf-package, without update status
        await StartDpsAsync(register: false, privileged: true);
        string package = OutsidePath("single.deb");
        File.WriteAllText(package, "not a ZIP file");
        DuetPluginService.IPC.InstallSystemPackage command = Dps!.Create<DuetPluginService.IPC.InstallSystemPackage>();
        command.PackageFile = package;
        await command.ExecuteAsync();

        Assert.That(FakeTool.Calls(Dps.Settings.SystemdRunCommand), Is.EqualTo(new[]
        {
            $"--collect --wait --pipe --quiet --unit=dsf-package {Dps.Settings.InstallLocalPackageCommand} --force-confold -i {package}"
        }));
        Assert.That(Dps.Bridge!.Modes, Is.Empty, "No update status was reported");
    }

    [Test]
    public async Task CombinedPackageIsUnpackedInstalledAndItsUpdateScriptRun()
    {
        // InstallSystemPackage.cs:90-104, 135-164 and 172-182
        await StartDpsAsync(register: false, privileged: true);
        string name = "combined-" + Guid.NewGuid().ToString("N");
        string package = OutsidePath(name + ".zip");
        using (ZipArchive archive = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            foreach (string entry in new[] { "first.deb", "second.deb", "update.sh" })
            {
                using StreamWriter writer = new(archive.CreateEntry(entry).Open());
                writer.Write("#!/bin/sh\n");
            }
        }
        DuetPluginService.IPC.InstallSystemPackage command = Dps!.Create<DuetPluginService.IPC.InstallSystemPackage>();
        command.PackageFile = package;
        await command.ExecuteAsync();

        string[] calls = FakeTool.Calls(Dps.Settings.SystemdRunCommand);
        Assert.That(calls, Has.Length.EqualTo(2));
        string scriptPrefix = "--collect --wait --pipe --quiet --unit=dsf-package ";
        Assert.That(calls[1], Does.StartWith(scriptPrefix).And.EndWith("/update.sh"));
        string unpacked = Path.GetDirectoryName(calls[1][scriptPrefix.Length..])!;
        Assert.That(Path.GetFileName(unpacked), Does.StartWith("dsf-package-"), "The package is unpacked into a new temporary directory");
        Assert.That(Path.GetDirectoryName(unpacked), Is.EqualTo(Path.GetTempPath().TrimEnd('/')));
        string prefix = $"--collect --wait --pipe --quiet --unit=dsf-package {Dps.Settings.InstallLocalPackageCommand} --force-confold -i ";
        Assert.That(calls[0], Does.StartWith(prefix));
        Assert.That(calls[0][prefix.Length..].Split(' '), Is.EquivalentTo(new[] { Path.Combine(unpacked, "first.deb"), Path.Combine(unpacked, "second.deb") }));
        Assert.That(Directory.Exists(unpacked), Is.False, "The unpacked package is deleted");

        // Unpacking, installing, update script, end of the update
        Assert.That(Dps.Bridge!.Modes.Count(mode => mode == DuetAPI.Connection.ConnectionMode.Command), Is.EqualTo(4));
        using (await Dcs.Model.AccessReadOnlyAsync())
        {
            Assert.That(Dcs.Model.SBC?.Upgrade, Is.Null);
        }
    }

    [Test]
    public async Task CombinedPackageIgnoresAPlantedDirectory()
    {
        // The root service used to unpack a combined package into <temp>/<name of the package file>. DWS uploads the package to a temporary file
        // in the same directory (MachineEndpoints.cs:725), so that name is known during the upload, and an existing directory of that name was
        // used together with what it held. Its files were installed as root and its update.sh run
        await StartDpsAsync(register: false, privileged: true);
        string name = "planted-" + Guid.NewGuid().ToString("N");
        string package = OutsidePath(name + ".zip");
        using (ZipArchive archive = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            using StreamWriter writer = new(archive.CreateEntry("only.deb").Open());
            writer.Write("package");
        }
        string planted = Path.Combine(Path.GetTempPath(), name);
        Directory.CreateDirectory(planted);
        File.WriteAllText(Path.Combine(planted, "planted.deb"), "planted");
        File.WriteAllText(Path.Combine(planted, "update.sh"), "#!/bin/sh\n");
        try
        {
            DuetPluginService.IPC.InstallSystemPackage command = Dps!.Create<DuetPluginService.IPC.InstallSystemPackage>();
            command.PackageFile = package;
            await command.ExecuteAsync();

            string[] calls = FakeTool.Calls(Dps.Settings.SystemdRunCommand);
            Assert.That(calls, Has.Length.EqualTo(1), "No update script is run");
            Assert.That(calls[0], Does.Not.Contain("planted.deb"));
            Assert.That(calls[0], Does.EndWith("/only.deb"));
        }
        finally
        {
            Directory.Delete(planted, true);
        }
    }

    [Test]
    public async Task FailingSystemPackageInstallationIsReported()
    {
        await StartDpsAsync(register: false, privileged: true);
        FakeTool.SetExitCode(Dps!.Settings.SystemdRunCommand, 3);
        string package = OutsidePath("failing.deb");
        File.WriteAllText(package, "not a ZIP file");
        DuetPluginService.IPC.InstallSystemPackage command = Dps.Create<DuetPluginService.IPC.InstallSystemPackage>();
        command.PackageFile = package;
        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await command.ExecuteAsync()))!;
        Assert.That(e.Message, Is.EqualTo("Failed to install system package (exit code 3)"));
    }

    [Test]
    public async Task SystemPackageIsUninstalled()
    {
        // UninstallSystemPackage.cs
        await StartDpsAsync(register: false, privileged: true);
        DuetPluginService.IPC.UninstallSystemPackage command = Dps!.Create<DuetPluginService.IPC.UninstallSystemPackage>();
        command.Package = "nano";
        await command.ExecuteAsync();
        Assert.That(FakeTool.Calls(Dps.Settings.UninstallLocalPackageCommand), Is.EqualTo(new[] { "-r nano" }));

        FakeTool.SetExitCode(Dps.Settings.UninstallLocalPackageCommand, 1);
        ArgumentException e = (await Assert.ThrowsAsync<ArgumentException>(async () => await command.ExecuteAsync()))!;
        Assert.That(e.Message, Is.EqualTo("Failed to uninstall system package (exit code 1)"));
    }
}
