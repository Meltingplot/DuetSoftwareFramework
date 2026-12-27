using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetAPI.Utility;
using DuetAPIClient;
using DuetControlServer.Model;
using DuetPluginService.PermissionManagers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using UnitTests.IPC;

namespace UnitTests.Plugins;

using File = System.IO.File;

/// <summary>
/// Plugin commands of a client (like DWS) that go through DCS to DuetPluginService: the regular service is the real DPS, the root service is
/// <see cref="FakePluginService"/>, which does what the root DPS does at installation and uninstallation (the AppArmor profile, InstallPlugin.cs:190-197 and
/// UninstallPlugin.cs:240-244) with the real AppArmorPermissionManager and a fake apparmor_parser
/// </summary>
[TestFixture]
public class DpsThroughDcs : DpsTestBase
{
    /// <summary>
    /// Connect a command connection. It must connect while no plugin service is registered, otherwise the test process is refused as untracked peer
    /// (DuetControlServer/IPC/Connection.cs:158-168)
    /// </summary>
    private async Task<CommandConnection> ConnectAsync()
    {
        CommandConnection connection = new();
        await connection.ConnectAsync(Dcs.SocketPath);
        return connection;
    }

    /// <summary>
    /// Start the root service that writes and removes the AppArmor profiles like the root DPS, after the regular service
    /// </summary>
    private async Task<FakePluginService> StartRootServiceAsync()
    {
        FakePluginService root = await FakePluginService.StartAsync(Dcs, asRoot: true);
        await WaitForPluginsStartedAsync();
        AppArmorPermissionManager permissionManager = new(new DuetPluginService.ServicePrivileges { IsPrivileged = true }, Options.Create(Dps!.Settings));
        root.Responder = async command =>
        {
            switch (command.GetProperty("command").GetString())
            {
                case "InstallPlugin":
                    {
                        using ZipArchive archive = ZipFile.OpenRead(command.GetProperty("pluginFile").GetString()!);
                        await using Stream manifestStream = archive.GetEntry("plugin.json")!.Open();
                        using JsonDocument manifest = await JsonDocument.ParseAsync(manifestStream);
                        Plugin plugin = new();
                        plugin.UpdateFromJson(manifest.RootElement, false);
                        if (!plugin.SbcPermissions.HasFlag(SbcPermissions.SuperUser))
                        {
                            await permissionManager.InstallProfileAsync(plugin, PluginDirectory, SdDirectory, CancellationToken.None);
                        }
                        break;
                    }
                case "UninstallPlugin":
                    await permissionManager.UninstallProfileAsync(new Plugin { Id = command.GetProperty("plugin").GetString()! }, CancellationToken.None);
                    break;
            }
            return FakePluginService.DefaultResponse(command);
        };
        return root;
    }

    [Test]
    public async Task PluginIsInstalledStartedStoppedAndUninstalled()
    {
        using CommandConnection client = await ConnectAsync();
        await StartDpsAsync();
        await using FakePluginService root = await StartRootServiceAsync();

        // InstallPlugin: DCS checks the package and forwards it to the regular service, which installs the files, then to the root service, which writes the
        // profile; DCS loads the manifest that DPS wrote (DuetControlServer/Commands/Plugins/InstallPlugin.cs:191-211)
        string package = PluginPackage.Create(OutsidePath("Lifecycle.zip"), new JsonObject
        {
            ["id"] = "Lifecycle",
            ["name"] = "Lifecycle",
            ["sbcExecutable"] = "plugin.sh",
            ["sbcPermissions"] = new JsonArray("readGCodes")
        }.ToJsonString(), ("dsf/plugin.sh", "#!/bin/sh\necho hello\nexec sleep 30"), ("dwc/Lifecycle.js", "js"), ("sd/macros/lifecycle.g", "M117"));
        await client.InstallPluginAsync(package);
        Plugin installed = (await GetFromDcsAsync("Lifecycle"))!;
        Assert.That(installed.DsfFiles, Is.EqualTo(new[] { "plugin.sh" }));
        Assert.That(installed.SdFiles, Is.EqualTo(new[] { "macros/lifecycle.g" }));
        Assert.That(await Dps!.GetPluginAsync("Lifecycle"), Is.Not.Null);
        Assert.That(File.ReadAllText(Dps.ProfilePath("Lifecycle")), Does.Contain($"  {Path.Combine(SdDirectory, "gcodes")}/** r,"));

        // StartPlugin: the regular service starts it and reports the PID
        await client.StartPluginAsync("Lifecycle");
        Assert.That((await GetFromDcsAsync("Lifecycle"))!.Pid, Is.EqualTo(Dps.Store.Processes["Lifecycle"].Id));
        Assert.That(await WaitForDcsMessageAsync("[Lifecycle]: hello"), Is.True);

        // StopPlugin: DCS marks it as being stopped (Pid 0), DPS stops it and reports -1 when it has exited
        await client.StopPluginAsync("Lifecycle");
        Assert.That(await DpsHost.WaitForAsync(async () => (await GetFromDcsAsync("Lifecycle"))!.Pid == -1), Is.True);
        Assert.That(Dps.Store.Processes.ContainsKey("Lifecycle"), Is.False);

        // UninstallPlugin: both services remove their part
        await client.UninstallPluginAsync("Lifecycle");
        Assert.That(await GetFromDcsAsync("Lifecycle"), Is.Null);
        Assert.That(await Dps.GetPluginAsync("Lifecycle"), Is.Null);
        Assert.That(Directory.Exists(Path.Combine(PluginDirectory, "Lifecycle")), Is.False);
        Assert.That(File.Exists(Path.Combine(SdDirectory, "macros/lifecycle.g")), Is.False);
        Assert.That(File.Exists(Dps.ProfilePath("Lifecycle")), Is.False);
    }

    [Test]
    public async Task UpgradeKeepsTheConfigFiles()
    {
        // Installing a plugin again uninstalls it with ForUpgrade first (DuetControlServer/Commands/Plugins/InstallPlugin.cs:158-165), DPS keeps the config files
        using CommandConnection client = await ConnectAsync();
        await StartDpsAsync();
        await using FakePluginService root = await StartRootServiceAsync();
        string manifest = new JsonObject { ["id"] = "Upgraded", ["name"] = "Upgraded", ["sbcConfigFiles"] = new JsonArray("upgraded.conf") }.ToJsonString();
        await client.InstallPluginAsync(PluginPackage.Create(OutsidePath("v1.zip"), manifest, ("sd/sys/upgraded.conf", "v1"), ("dsf/v1", "v1")));
        File.WriteAllText(Path.Combine(SdDirectory, "sys/upgraded.conf"), "changed by the user");

        await client.InstallPluginAsync(PluginPackage.Create(OutsidePath("v2.zip"), manifest, ("sd/sys/upgraded.conf", "v2"), ("dsf/v2", "v2")));
        Assert.That(File.ReadAllText(Path.Combine(SdDirectory, "sys/upgraded.conf")), Is.EqualTo("changed by the user"));
        Assert.That(File.Exists(Path.Combine(PluginDirectory, "Upgraded/dsf/v1")), Is.False);
        Assert.That(File.Exists(Path.Combine(PluginDirectory, "Upgraded/dsf/v2")), Is.True);
        Assert.That((await GetFromDcsAsync("Upgraded"))!.DsfFiles, Is.EqualTo(new[] { "v2" }));
    }

    [Test]
    public async Task ErrorsOfDpsReachTheClient()
    {
        // DCS knows the plugin, DPS does not: the error of DPS is passed on (DuetControlServer/IPC/Processors/PluginService.cs:280-291)
        using CommandConnection client = await ConnectAsync();
        await StartDpsAsync();
        await AddToDcsAsync(new Plugin { Id = "OnlyInDcs", Name = "OnlyInDcs", SbcExecutable = "plugin.sh", Pid = -1 });
        InternalServerException e = (await Assert.ThrowsAsync<InternalServerException>(async () => await client.StartPluginAsync("OnlyInDcs")))!;
        Assert.That(e.Message, Does.Contain("Plugin OnlyInDcs not found by service"));
    }

    /// <summary>
    /// SU6 (design/open-findings.md): DCS rolled a failed installation back through the regular service only. For a plugin with SuperUser the root service
    /// installs the plugin directory and the manifest and registers the plugin before that (DuetPluginService/Commands/InstallPlugin.cs:200-208, :259-263),
    /// so it kept all of it, and DCS and the root service would load the manifest again at the next start (Model/PeriodicUpdateService.cs:97-125,
    /// DuetPluginService/PluginService.cs:43-77). Now each service that has the plugin on record gets the rollback
    /// (DuetControlServer/Commands/Plugins/InstallPlugin.cs:171-197). Since upstream 03d935af7 the root service comes first. Any other plugin it registers
    /// only once its part has succeeded, so it gets the rollback when the regular service fails after it, whatever the permissions of the plugin
    /// </summary>
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task FailedInstallationIsRolledBackByTheServicesThatHaveItOnRecord(bool superUser, bool regularServiceFails)
    {
        using CommandConnection client = await ConnectAsync();
        await StartDpsAsync();
        await using FakePluginService root = await StartRootServiceAsync();
        await EnableRootPluginSupportAsync();
        root.Responder = command => Task.FromResult((!regularServiceFails && command.GetProperty("command").GetString() == "InstallPlugin")
            ? "{\"success\":false,\"errorType\":\"ArgumentException\",\"errorMessage\":\"Failed to install packages for plugin Failing, package manager exited with code 1\"}"
            : FakePluginService.DefaultResponse(command));

        // The regular service fails at the last SD file if a directory is in its way
        if (regularServiceFails)
        {
            Directory.CreateDirectory(Path.Combine(SdDirectory, "sys/blocked.g"));
        }
        string package = PluginPackage.Create(OutsidePath("Failing.zip"), new JsonObject
        {
            ["id"] = "Failing",
            ["name"] = "Failing",
            ["sbcExecutable"] = "plugin.sh",
            ["sbcPermissions"] = new JsonArray(superUser ? "superUser" : "readGCodes")
        }.ToJsonString(), ("dsf/plugin.sh", "#!/bin/sh\nexec sleep 30"), ("dwc/Failing.js", "js"), ("sd/macros/failing.g", "M117"), ("sd/sys/blocked.g", "M117"));
        InternalServerException e = (await Assert.ThrowsAsync<InternalServerException>(async () => await client.InstallPluginAsync(package)))!;
        Assert.That(e.Message, Does.Contain(regularServiceFails ? "blocked.g" : "Failed to install packages for plugin Failing"));

        // The regular service has removed its part
        Assert.That(File.Exists(Path.Combine(SdDirectory, "macros/failing.g")), Is.False);
        Assert.That(Path.Exists(Path.Combine(SdDirectory, "www/Failing.js")), Is.False);
        Assert.That(Directory.Exists(Path.Combine(PluginDirectory, "Failing")), Is.False);
        Assert.That(await Dps!.GetPluginAsync("Failing"), Is.Null);
        Assert.That(await GetFromDcsAsync("Failing"), Is.Null);

        // The root service gets the rollback only if it has the plugin on record
        JsonElement[] rollbacks = [.. root.ReceivedCommands.Where(command => command.GetProperty("command").GetString() == "UninstallPlugin")];
        Assert.That(root.ReceivedCommands.Any(command => command.GetProperty("command").GetString() == "InstallPlugin"), Is.True);
        if (superUser || regularServiceFails)
        {
            Assert.That(rollbacks, Has.Length.EqualTo(1));
            Assert.That(rollbacks[0].GetProperty("plugin").GetString(), Is.EqualTo("Failing"));
            Assert.That(rollbacks[0].GetProperty("forRollback").GetBoolean(), Is.True);
            Assert.That(rollbacks[0].GetProperty("forUpgrade").GetBoolean(), Is.False);
        }
        else
        {
            Assert.That(rollbacks, Is.Empty);
        }
    }

    /// <summary>
    /// "By default root plugins are not allowed" (PLUGINS.md:15-16): DCS refuses to install a plugin with SuperUser unless RootPluginSupport is set. The
    /// plugin directory belongs to the dsf user, and plugins with ManagePlugins may write it (AppArmorPermissionManager.cs:69-72), ManagePlugins is also what
    /// ReloadPlugin and StartPlugin require (DuetAPI/Commands/Plugins). So ReloadPlugin makes the check of the installation
    /// (DuetSharedLibrary/PluginManifestCheck.cs), and StartPlugin makes it again before it sends a plugin with SuperUser to the root service
    /// </summary>
    [Test]
    public async Task RootPluginIsNotStartedWithoutRootPluginSupport()
    {
        using CommandConnection client = await ConnectAsync();
        await StartDpsAsync();
        await using FakePluginService root = await StartRootServiceAsync();
        Assert.That(DcsSettings.RootPluginSupport, Is.False);

        Directory.CreateDirectory(Path.Combine(PluginDirectory, "Escalated/dsf"));
        File.WriteAllText(Path.Combine(PluginDirectory, "Escalated.json"), "{\"id\":\"Escalated\",\"name\":\"Escalated\",\"sbcExecutable\":\"plugin.sh\",\"sbcPermissions\":[\"superUser\"]}");
        InternalServerException e = (await Assert.ThrowsAsync<InternalServerException>(async () => await client.ReloadPluginAsync("Escalated")))!;
        Assert.That(e.Message, Does.Contain("Plugins with super-user permissions are not allowed"));
        Assert.That(await GetFromDcsAsync("Escalated"), Is.Null);

        // A root plugin that is known already, e.g. from a time with root plugin support, is not started either
        await AddToDcsAsync(new Plugin { Id = "Escalated", Name = "Escalated", SbcExecutable = "plugin.sh", SbcPermissions = SbcPermissions.SuperUser, Pid = -1 });
        e = (await Assert.ThrowsAsync<InternalServerException>(async () => await client.StartPluginAsync("Escalated")))!;
        Assert.That(e.Message, Does.Contain("Plugins with super-user permissions are not allowed"));

        // Also not as dependency of another plugin
        await AddToDcsAsync(new Plugin { Id = "Dependent", Name = "Dependent", SbcExecutable = "plugin.sh", SbcPluginDependencies = { "Escalated" }, Pid = -1 });
        e = (await Assert.ThrowsAsync<InternalServerException>(async () => await client.StartPluginAsync("Dependent")))!;
        Assert.That(e.Message, Does.Contain("Plugins with super-user permissions are not allowed"));
        Assert.That(root.ReceivedCommands.Any(command => command.GetProperty("command").GetString() == "StartPlugin"), Is.False,
            "The root service was asked to start a root plugin");
    }

    [Test]
    public async Task RootPluginIsStartedWithRootPluginSupport()
    {
        using CommandConnection client = await ConnectAsync();
        await StartDpsAsync();
        await using FakePluginService root = await StartRootServiceAsync();
        await EnableRootPluginSupportAsync();

        File.WriteAllText(Path.Combine(PluginDirectory, "Allowed.json"), "{\"id\":\"Allowed\",\"name\":\"Allowed\",\"sbcExecutable\":\"plugin.sh\",\"sbcPermissions\":[\"superUser\"]}");
        await client.ReloadPluginAsync("Allowed");
        await client.StartPluginAsync("Allowed");
        Assert.That(root.ReceivedCommands.Count(command => command.GetProperty("command").GetString() == "StartPlugin"), Is.EqualTo(1));
    }

    /// <summary>
    /// DuetPiManagementPlugin is a root plugin that its package puts into the plugin directory (pkg/common/duetpimanagementplugin/opt/dsf/plugins), DCS
    /// loads it at start (Model/PeriodicUpdateService.cs) and the postinst script reloads and starts it with PluginManager
    /// (pkg/deb/duetpimanagementplugin/DEBIAN/postinst). Its manifest is read-only and belongs to root, which marks it as plugin of a system package that may run
    /// without root plugin support (PluginManifestCheck.IsInstalledByPackage). A test cannot create a file of root, so the read-only manifest here belongs to
    /// the user of the test, and DCS needs root plugin support for it like for any other root plugin
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task DuetPiManagementPluginNotOwnedByRootNeedsRootPluginSupport(bool rootPluginSupport)
    {
        // pkg/deb/build.sh replaces DSFVER by the version of DSF
        string manifest = File.ReadAllText(DpsHost.ShippedFile("pkg/common/duetpimanagementplugin/opt/dsf/plugins/DuetPiManagementPlugin.json"))
            .Replace("DSFVER", DuetSharedLibrary.VersionHelper.GetVersion());
        File.WriteAllText(Path.Combine(PluginDirectory, "DuetPiManagementPlugin.json"), manifest);
        File.SetUnixFileMode(Path.Combine(PluginDirectory, "DuetPiManagementPlugin.json"), UnixFileMode.UserRead | UnixFileMode.GroupRead);
        if (rootPluginSupport)
        {
            await EnableRootPluginSupportAsync();
        }
        PeriodicUpdateService periodicUpdateService = Dcs.Services.GetServices<IHostedService>().OfType<PeriodicUpdateService>().Single();
        await periodicUpdateService.StartAsync(CancellationToken.None);
        await periodicUpdateService.StopAsync(CancellationToken.None);

        using CommandConnection client = await ConnectAsync();
        await StartDpsAsync();
        await using FakePluginService root = await StartRootServiceAsync();
        if (rootPluginSupport)
        {
            Assert.That((await GetFromDcsAsync("DuetPiManagementPlugin"))!.SbcPermissions, Is.EqualTo(SbcPermissions.SuperUser));
            await client.StartPluginAsync("DuetPiManagementPlugin");
            Assert.That(root.ReceivedCommands.Count(command => command.GetProperty("command").GetString() == "StartPlugin"), Is.EqualTo(1));
        }
        else
        {
            Assert.That(await GetFromDcsAsync("DuetPiManagementPlugin"), Is.Null);
            Assert.That(DcsLog.Entries.Any(entry => entry.Message == "Skipping plugin manifest DuetPiManagementPlugin.json: Plugins with super-user permissions are not allowed"), Is.True);
            InternalServerException e = (await Assert.ThrowsAsync<InternalServerException>(async () => await client.StartPluginAsync("DuetPiManagementPlugin")))!;
            Assert.That(e.Message, Does.Contain("Plugin DuetPiManagementPlugin not found"));
        }
    }
}
