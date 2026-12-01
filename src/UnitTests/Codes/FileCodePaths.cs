using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Codes;

/// <summary>
/// M20, M470 and M472 with a path that DSF cannot resolve or that names no directory. FilePathResolver refuses a path that leaves its volume
/// with an ArgumentException (FilePathResolver.cs:70). M38 (upstream 26818b28f) and M471 resolve their paths inside their try blocks and report
/// that like any other failure of the code. M20, M470 and M472 resolved them before, so the exception left the handler and the code, and the
/// plain M20 did the same with the DirectoryNotFoundException of a missing directory
/// </summary>
[TestFixture]
public class FileCodePaths
{
    private FakeFirmwareHost _host = null!;

    /// <summary>
    /// Name of an entry next to the base directory of the host, which "0:/../" + name resolves to
    /// </summary>
    private string _outside = null!;

    [SetUp]
    public async Task SetUp()
    {
        _host = await FakeFirmwareHost.StartAsync();
        _outside = $"dsf-file-code-paths-{Guid.NewGuid():N}";
        Directory.CreateDirectory(Path.Combine(_host.BaseDirectory, "empty"));
    }

    [TearDown]
    public async Task TearDown()
    {
        string outside = OutsidePath();
        if (Directory.Exists(outside))
        {
            Directory.Delete(outside, true);
        }
        System.IO.File.Delete(outside);
        await _host.DisposeAsync();
    }

    /// <summary>
    /// Physical path of the entry next to the base directory
    /// </summary>
    private string OutsidePath() => Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_host.BaseDirectory)))!, _outside);

    /// <summary>
    /// Codes that reached the firmware, including those it discarded
    /// </summary>
    private string[] Received() => [.. _host.Firmware.GetReceivedCodes().Select(code => code.Text)];

    [Test]
    public async Task ListingOfADirectoryOutsideTheVolumeIsEmpty()
    {
        // The directory exists and has a file, so a listing that left the volume would show it
        Directory.CreateDirectory(OutsidePath());
        System.IO.File.WriteAllText(Path.Combine(OutsidePath(), "outside.g"), "G1 X1\n");

        // RRF lists nothing for a directory it cannot open (GCodes2.cpp:1110-1130), so only its header remains (:1105). DSF answers like for an empty directory
        string empty = await _host.ExecuteAsync("M20 P\"0:/empty\"");
        Assert.That(empty, Is.EqualTo("GCode files:\n"));
        Assert.That(await _host.ExecuteAsync($"M20 P\"0:/../{_outside}\""), Is.EqualTo(empty));
        Assert.That(Received(), Is.Empty);
    }

    [Test]
    public async Task ListingOfAMissingDirectoryIsEmpty()
    {
        // Same as above for a directory that does not exist; DSF threw the DirectoryNotFoundException of Directory.EnumerateFileSystemEntries before
        Assert.That(await _host.ExecuteAsync("M20 P\"0:/missing\""), Is.EqualTo(await _host.ExecuteAsync("M20 P\"0:/empty\"")));
        Assert.That(Received(), Is.Empty);
    }

    [TestCase(2)]
    [TestCase(3)]
    public async Task JsonListingOfADirectoryOutsideTheVolumeReportsErr2(int type)
    {
        Directory.CreateDirectory(OutsidePath());

        // FileLists answers {"err":2} for a missing directory (FileLists.cs:104-110, :255-261), RRF reports err 2 for a directory that does not exist (RepRap.cpp:1413-1416)
        string missing = await _host.ExecuteAsync($"M20 S{type} P\"0:/missing\"");
        Assert.That(missing, Is.EqualTo("{\"err\":2}\n"));
        Assert.That(await _host.ExecuteAsync($"M20 S{type} P\"0:/../{_outside}\""), Is.EqualTo(missing));
        Assert.That(Received(), Is.Empty);
    }

    [Test]
    public async Task CreatingADirectoryOutsideTheVolumeIsAnError()
    {
        // Reported like any other failure of M470 (MCodeHandler.cs, case 470), with the code in front like any DSF error (Executed.cs:103-107)
        Assert.That(await _host.ExecuteAsync($"M470 P\"0:/../{_outside}\""),
            Is.EqualTo($"Error: M470: Failed to create directory 0:/../{_outside}: Path ../{_outside} escapes the volume root directory\n"));
        Assert.That(Directory.Exists(OutsidePath()), Is.False);
        Assert.That(Received(), Is.Empty);
    }

    [Test]
    public async Task UnknownDriveIsHandledLikeAPathOutsideTheVolume()
    {
        // FilePathResolver throws the same ArgumentException for a drive without a volume (FilePathResolver.cs:95, :119). RRF reports err 1 in JSON
        // for a drive that is not mounted (RepRap.cpp:1407-1410) where DSF reports err 2, so only the plain listing is compared here
        Assert.That(await _host.ExecuteAsync("M20 P\"7:/gcodes\""), Is.EqualTo(await _host.ExecuteAsync("M20 P\"0:/empty\"")));
        Assert.That(await _host.ExecuteAsync("M470 P\"7:/x\""), Is.EqualTo("Error: M470: Failed to create directory 7:/x: Invalid drive index\n"));
        Assert.That(await _host.ExecuteAsync("M472 P\"7:/x\""), Is.EqualTo("Error: M472: Failed to delete file or directory 7:/x: Invalid drive index\n"));
        Assert.That(Received(), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeletingOutsideTheVolumeIsAnError(bool directory)
    {
        if (directory)
        {
            Directory.CreateDirectory(OutsidePath());
        }
        else
        {
            System.IO.File.WriteAllText(OutsidePath(), "G1 X1\n");
        }

        // Reported like any other failure of M472 (MCodeHandler.cs, case 472), and the entry stays
        Assert.That(await _host.ExecuteAsync($"M472 P\"0:/../{_outside}\" R1"),
            Is.EqualTo($"Error: M472: Failed to delete file or directory 0:/../{_outside}: Path ../{_outside} escapes the volume root directory\n"));
        Assert.That(Path.Exists(OutsidePath()), Is.True);
        Assert.That(Received(), Is.Empty);
    }
}
