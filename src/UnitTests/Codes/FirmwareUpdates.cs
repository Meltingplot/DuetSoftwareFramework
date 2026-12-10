using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Codes;

/// <summary>
/// Tests for M997 that end before an update starts. The updates themselves, which stop the plugins, flash the firmware through the IAP
/// program emulated by the fake firmware and may write the start error file, are in <see cref="FirmwareUpdateFlashing"/>
/// </summary>
[TestFixture]
public class FirmwareUpdates
{
    private const string IapFile = "Duet3_SBCiap32_MB6HC.bin";

    // Board firmware file of the fake object model
    private const string FirmwareFile = "Duet3Firmware_MB6HC.bin";

    private FakeFirmwareHost? _host;

    [TearDown]
    public async Task TearDown()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
    }

    /// <summary>
    /// Start the host. The start error file is moved to the temporary directory in case an update is started after all
    /// </summary>
    /// <param name="iapFileName">IAP file name of the main board or null if RRF does not report one</param>
    private async Task<FakeFirmwareHost> StartAsync(string? iapFileName)
    {
        _host = await FakeFirmwareHost.StartAsync(
            firmware =>
            {
                if (iapFileName is not null)
                {
                    firmware.ObjectModel.Set("boards[0].iapFileNameSBC", iapFileName);
                }
            },
            settings => settings.StartErrorFile = Path.Combine(settings.BaseDirectory, "startError.txt"));
        return _host;
    }

    private string[] Received() => [.. _host!.Firmware.GetReceivedCodes().Select(code => code.Text)];

    [Test]
    public async Task UpdateWithoutIapFileName()
    {
        FakeFirmwareHost host = await StartAsync(null);

        Assert.That(await host.ExecuteAsync("M997"), Is.EqualTo("Error: M997: Cannot update firmware because IAP and firmware filenames are unknown\n"));
        Assert.That(Received(), Is.Empty);
    }

    [Test]
    public async Task UpdateWithoutIapFile()
    {
        FakeFirmwareHost host = await StartAsync(IapFile);

        Assert.That(await host.ExecuteAsync("M997"), Is.EqualTo($"Error: M997: Failed to find IAP file {IapFile}\n"));
        Assert.That(Received(), Is.Empty);
    }

    [Test]
    public async Task UpdateWithoutFirmwareFile()
    {
        FakeFirmwareHost host = await StartAsync(IapFile);
        System.IO.File.WriteAllText(Path.Combine(host.BaseDirectory, "firmware", IapFile), "iap");

        // The wiki: S0 (default) updates the main board firmware, which needs the IAP binary and the firmware on the SD card
        Assert.That(await host.ExecuteAsync("M997 S0"), Is.EqualTo($"Error: M997: Failed to find firmware file {FirmwareFile}\n"));
        Assert.That(await host.ExecuteAsync("M997 P\"custom.bin\""), Is.EqualTo("Error: M997: Failed to find firmware file custom.bin\n"));
        Assert.That(Received(), Is.Empty);
        Assert.That(System.IO.File.Exists(Path.Combine(host.BaseDirectory, "startError.txt")), Is.False);
    }

    [Test]
    public async Task UpdateWithIapFileInSystemDirectory()
    {
        // Before RRF 3.3 the update files were stored in 0:/sys (wiki), DCS still finds the IAP file there
        FakeFirmwareHost host = await StartAsync(IapFile);
        System.IO.File.WriteAllText(Path.Combine(host.BaseDirectory, "sys", IapFile), "iap");

        Assert.That(await host.ExecuteAsync("M997"), Is.EqualTo($"Error: M997: Failed to find firmware file {FirmwareFile}\n"));
        Assert.That(Received(), Is.Empty);
    }

    [Test]
    public async Task UpdateDsfWithoutManagementPlugin()
    {
        FakeFirmwareHost host = await StartAsync(null);

        // The wiki: S2 updates the DSF packages, DuetPiManagementPlugin intercepts it
        Assert.That(await host.ExecuteAsync("M997 S2"), Is.EqualTo("Error: M997: Cannot update DSF because DuetPiManagementPlugin is not started\n"));
        Assert.That(Received(), Is.Empty);
    }

    /// <summary>
    /// A package upgrade stops DuetPiManagementPlugin halfway through, so M997 S2 is not an error while one is in progress (MCodeHandler.cs:1497-1510).
    /// The flag is set by SetUpdateStatus (Commands/Generic/SetUpdateStatus.cs:21)
    /// </summary>
    [Test]
    public async Task UpdateDsfDuringPackageUpgrade()
    {
        FakeFirmwareHost host = await StartAsync(null);
        using (await host.Model.AccessReadWriteAsync())
        {
            host.Model.IsUpdating = true;
        }

        Assert.That(await host.ExecuteAsync("M997 S2"), Is.EqualTo("\n"));
        Assert.That(Received(), Is.Empty);
    }

    /// <summary>
    /// DCS updates module 0 itself, and RRF updates the other modules given with it before that, as a combined M997 does in standalone mode
    /// (MCodeHandler.cs:1346-1370). Without the firmware file the update of module 0 stops before anything is flashed, so the modules RRF got
    /// are the only effect. They used to be dropped silently, the fork refused them since f2048aa54 and upstream 35d31a58f passes them on
    /// </summary>
    [TestCase("M997 S0:4", "M997 S4")]
    [TestCase("M997 S4:0", "M997 S4")]
    [TestCase("M997 S0:1:4:1", "M997 S1:4:1")]
    public async Task UpdateOfMainBoardWithOtherModules(string code, string moduleCode)
    {
        FakeFirmwareHost host = await StartAsync(IapFile);
        System.IO.File.WriteAllText(Path.Combine(host.BaseDirectory, "firmware", IapFile), "iap");

        Assert.That(await host.ExecuteAsync(code), Is.EqualTo($"Error: M997: Failed to find firmware file {FirmwareFile}\n"));
        Assert.That(Received(), Is.EqualTo(new[] { moduleCode }));
        Assert.That(host.Firmware.GetIapSegments(), Is.Empty);
        Assert.That(System.IO.File.Exists(Path.Combine(host.BaseDirectory, "startError.txt")), Is.False);
    }

    /// <summary>
    /// A module that fails stops the update before module 0: module 2 is DSF, which DuetPiManagementPlugin updates, and P names the file of
    /// exactly one module like in RRF (GCodes3.cpp:807)
    /// </summary>
    [TestCase("M997 S0:2", "Error: M997: Cannot update DSF because DuetPiManagementPlugin is not started\n")]
    [TestCase("M997 S0:4 P\"custom.bin\"", "Error: M997: Filename can only be provided when updating exactly one module\n")]
    public async Task UpdateOfMainBoardWithFailingModule(string code, string error)
    {
        FakeFirmwareHost host = await StartAsync(IapFile);
        System.IO.File.WriteAllText(Path.Combine(host.BaseDirectory, "firmware", IapFile), "iap");
        System.IO.File.WriteAllText(Path.Combine(host.BaseDirectory, "firmware", FirmwareFile), "firmware");

        Assert.That(await host.ExecuteAsync(code), Is.EqualTo(error));
        Assert.That(Received(), Is.Empty);
        Assert.That(host.Firmware.GetIapSegments(), Is.Empty);
        Assert.That(System.IO.File.Exists(Path.Combine(host.BaseDirectory, "startError.txt")), Is.False);
    }

    [TestCase("M997 S1")]
    [TestCase("M997 B121")]
    [TestCase("M997 S3 B121")]
    public async Task UpdateOfOtherModule(string code)
    {
        FakeFirmwareHost host = await StartAsync(null);

        // Modules other than the main board firmware and DSF, and other boards, are updated by RRF
        Assert.That(await host.ExecuteAsync(code), Is.EqualTo("\n"));
        Assert.That(Received(), Is.EqualTo(new[] { code }));
    }
}
