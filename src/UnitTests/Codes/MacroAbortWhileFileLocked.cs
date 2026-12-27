using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Files;
using DuetControlServer.Link.Channel;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Codes;

/// <summary>
/// Tests that a code of a macro that fails in DSF ends the macro when the lock of the macro file is busy at that moment (design/open-findings.md, UT1).
/// The failing code ends all files of its channel (ProcessInternally.cs:42-52). If the reader of the macro holds the lock of the file (CodeFile.cs:397),
/// the abort waits for it (Processor.cs:982) and then cancels the token of the macro under that lock (Processor.cs:1005, MacroFile.cs:241). That token
/// is the one the failing code passed to the abort (ProcessInternally.cs:46, LinkInterface.cs:569), so the rest of ProcessInternally runs on the
/// same thread while the lock is still held. Code.SetException of the fork then took the same lock synchronously and the thread waited for itself
/// </summary>
[TestFixture]
public class MacroAbortWhileFileLocked
{
    // DSF throws while it substitutes the SBC fields of a code outside a loop (CodeFile.GetIterations)
    private const string FailingInDsf = "G1 X{iterations}";

    // RRF refuses to set an unknown variable (SbcInterface.cpp:1137-1143), so SetVariableAsync throws in KeywordHandler
    private const string RefusedByFirmware = "set var.missing = 1";

    [TestCase(FailingInDsf)]
    [TestCase(RefusedByFirmware)]
    public async Task FailingCodeEndsTheMacroWhileItsFileIsLocked(string failingLine)
    {
        FakeFirmwareHost host = await FakeFirmwareHost.StartAsync();
        bool stopped = false;
        try
        {
            // RRF holds G4 P0, so the failing code waits in its flush until the test holds the lock of the macro file
            using ManualResetEventSlim releaseG4 = new();
            host.Firmware.OnCode("G4", code => (code.Text == "G4 P0" && !releaseG4.IsSet) ? FakeReply.NotFinished : null);
            string readUpTo = $"G4 P0\n{failingLine}";
            host.WriteMacro("test.g", $"{readUpTo}\nG4 P1\nglobal after = true\n");
            Task<string> m98 = host.StartCode("M98 P\"test.g\"");

            // Take the lock as the reader does, once the reader has read the failing line
            Processor http = host.Services.GetRequiredService<Manager>()[CodeChannel.HTTP];
            Stopwatch stopwatch = Stopwatch.StartNew();
            IDisposable? fileLock = null;
            MacroFile? macro = null;
            while (fileLock is null)
            {
                Assert.That(stopwatch.Elapsed, Is.LessThan(FakeFirmwareHost.DefaultTimeout), "The macro did not read the failing line");
                macro = http.CurrentState.File as MacroFile;
                if (macro is not null)
                {
                    IDisposable candidate = await macro.LockAsync(CancellationToken.None);
                    if (macro.Position >= readUpTo.Length)
                    {
                        fileLock = candidate;
                        break;
                    }
                    candidate.Dispose();
                }
                await Task.Delay(10);
            }
            Assert.That(macro!.IsAborted, Is.False, "The failing code ended the macro before the test held its lock");

            // Let the code fail. The abort of all files clears the start code of the macro level right before it waits for the lock (Processor.cs:977-982),
            // the rest up to that wait runs on the same thread without a further wait
            releaseG4.Set();
            while (http.CurrentState.StartCode is not null)
            {
                Assert.That(stopwatch.Elapsed, Is.LessThan(FakeFirmwareHost.DefaultTimeout * 2), "The failing code did not abort the files of its channel");
                await Task.Delay(10);
            }
            await Task.Delay(200);
            fileLock.Dispose();

            string reply;
            try
            {
                reply = await m98.WaitAsync(FakeFirmwareHost.DefaultTimeout);
            }
            catch (TimeoutException)
            {
                Assert.Fail("M98 did not finish, a thread of DSF waits for the lock of the macro file that it holds itself");
                throw;
            }

            string[] executed = [.. host.Firmware.GetExecutedCodes(CodeChannel.HTTP).Select(code => code.Text).Where(text => !text.StartsWith("M98 P\"test.g\""))];
            Assert.That(executed, Is.EqualTo(new[] { "G4 P0" }), $"reply: {reply}");
            Assert.That(host.Firmware.ObjectModel.TryGetGlobal("after", out _), Is.False, "the global of the line after the failing one was created");
            using (await host.Model.AccessReadOnlyAsync())
            {
                Assert.That(host.Model.Messages.Count(message => message.Type == MessageType.Error && message.Content.StartsWith("in file test.g line 2: ")), Is.EqualTo(1));
            }
        }
        finally
        {
            // A DSF that waits for itself does not stop either, so the host is stopped on another thread and left behind then
            try
            {
                await Task.Run(() => host.DisposeAsync().AsTask()).WaitAsync(FakeFirmwareHost.DefaultTimeout * 2);
                stopped = true;
            }
            catch (TimeoutException)
            {
                // checked below
            }
        }
        Assert.That(stopped, Is.True, "The services did not stop");
    }
}
