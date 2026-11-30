using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Files;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using UnitTests.IPC;

namespace UnitTests.Codes;

/// <summary>
/// MS1 of design/open-findings.md: M98 of a macro in a directory that does not exist. Opening it throws a <see cref="System.IO.DirectoryNotFoundException"/>
/// (the FileStream of CodeFile.cs:69), which FileFactory.CreateMacro logged as "Failed to start macro file" at level Error with the exception until the
/// fix, while a missing file in an existing directory (<see cref="System.IO.FileNotFoundException"/>) is "not found" at level Debug (FileFactory.cs:67-81
/// at 9b0bd8e55). Both end the same for RRF: CreateMacro returns null and the channel reports the macro as failed (Link/Channel/Processor.cs:1714-1730)
/// </summary>
[TestFixture]
public class MacroInMissingDirectory
{
    private FakeFirmwareHost? _host;

    private FakeFirmwareHost Host => _host!;

    [TearDown]
    public async Task TearDown()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
    }

    /// <summary>
    /// A macro in a missing directory gives the same reply and the same log entry of FileFactory as a missing macro in an existing directory
    /// </summary>
    [Test]
    public async Task MissingDirectoryIsNotFound()
    {
        _host = await FakeFirmwareHost.StartAsync(minimumLogLevel: LogLevel.Debug);
        IpcLog log = IpcLog.Attach(Host, LogLevel.Debug);

        string missingFile = await Host.ExecuteAsync("M98 P\"missing.g\"");
        string missingDirectory = await Host.ExecuteAsync("M98 P\"nodir/missing.g\"");

        Assert.That(missingFile, Does.Contain("missing.g"));
        Assert.That(missingDirectory, Is.EqualTo(missingFile.Replace("missing.g", "nodir/missing.g")), "M98 of a macro in a missing directory replied differently from a missing macro");

        IpcLog.Entry[] entries = [.. log.Entries.Where(entry => entry.Category == typeof(FileFactory).FullName)];
        Assert.That(entries.Select(entry => (entry.Level, entry.Exception)), Is.EqualTo(new (LogLevel, System.Exception?)[] { (LogLevel.Debug, null), (LogLevel.Debug, null) }), string.Join("\n", entries.Select(entry => entry.ToString())));
        Assert.That(entries[0].Message, Does.Match("^Macro file .*missing.g not found$"));
        Assert.That(entries[1].Message, Is.EqualTo(entries[0].Message.Replace("missing.g", "nodir/missing.g")));
    }
}
