using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// J4 of design/job-path-regression-plan.md: start.g and print/prepare.g stop the start of the job with M0 or M2 and return with M99. A stop code on
/// the File channel, also from a macro of the job, stops the print with a normal completion (GCodes2.cpp:818-833 at RRF 00da63feb): RRF deletes
/// resurrect.g through DSF and runs stop.g in the stopping state of File (GCodes.cpp:5113-5121, GCodes4.cpp:836-857). DSF cancels the job file when it
/// handles the stop code (MCodeHandler.cs:106-163) and finishes the job normally (JobProcessor.cs:1040, :858)
/// </summary>
/// <remarks>
/// <para>
/// Each case runs twice. At standstill, as on the printer, where nothing moves before start.g or the checks of prepare.g, RRF stops the print in the
/// first call of the stop code. With moves still queued the stop code waits for them first (DoSync, GCodes2.cpp:823-826); the test holds the first
/// call of each stop code for that, as FakeFirmwarePrintingTests.StopCodeThatWaitsForMovesRunsStopGAsItsMacro does. Both run stop.g as a macro of the
/// stop code, which DSF stacks on the macro with the stop code: the stop code comes from DSF as a binary code, which is executing from the start
/// (SbcInterface.cpp:2386-2389, BinaryParser.cpp:184), so StopPrint picks stoppingFromCode (GCodes.cpp:5118, GCodes4.cpp:836-849) whether or not the
/// first call finishes. Before the fake firmware followed that, it treated the stop code at standstill as not executing, File requested stop.g as a
/// system macro, DSF refused it (Processor.cs:1671-1676) and the standstill cases hung: JP1 in design/open-findings.md, which the lab printer did not
/// reproduce on 2026-11-30.
/// </para>
/// <para>
/// The M2 lines of both macros run only while a job is simulated (start.g:4, prepare.g:13), which the fake firmware does not emulate. Their scenarios
/// run the M2 lines with their machine mode guards, but without the simulation guard; both guards fail, so two M2 run. The door loop of prepare.g
/// (:43-54) needs answers to M291 S2 boxes and is left out until the fake firmware answers them, its M0 (:46) is the same code in the same place as
/// the one of :59-62
/// </para>
/// </remarks>
[TestFixture]
public class J4JobStartStops : ChxJobScenario
{
    /// <summary>
    /// start.g refuses the job before its first code: stop code, its line in the pin, the lines of the excerpt, the number of stop codes that run and the
    /// change of the object model
    /// </summary>
    private static IEnumerable<object[]> StartMacroStops()
    {
        // start.g:29-36, a coolant loop fan stands still
        yield return ["M0", 35, (29, 36), 1, (Action<JsonObject>)(model => model["global"]!["fan_stalled"] = new JsonArray(0))];
        // start.g:41-45, the emergency stop failed its monthly check
        yield return ["M0", 44, (41, 45), 1, (Action<JsonObject>)(model => model["global"]!["self_test_estop_state"] = 2)];
        // start.g:56-60, a failed quick self-test
        yield return ["M0", 59, (56, 60), 1, (Action<JsonObject>)(model => model["global"]!["self_test_failed"]![0] = "quick: X")];
        // start.g:87-89, weekly-before-job.g (:86) has failed
        yield return ["M0", 88, (87, 89), 1, (Action<JsonObject>)(model => model["global"]!["result"] = 1)];
        // start.g:5-12 without the simulation guard of :4, the machine is not in automatic mode
        yield return ["M2", 7, (5, 12), 2, (Action<JsonObject>)(model => model["global"]!["machine_mode"] = "manual")];
    }

    private static IEnumerable<TestCaseData> StartMacroStopsAtStandstill() =>
        StartMacroStops().Select(item => new TestCaseData(item).SetName($"StartGStopsAtStandstill({item[0]} at start.g:{item[1]})"));

    private static IEnumerable<TestCaseData> StartMacroStopsWhileMovesAreQueued() =>
        StartMacroStops().Select(item => new TestCaseData(item).SetName($"StartGStopsWhileMovesAreQueued({item[0]} at start.g:{item[1]})"));

    [TestCaseSource(nameof(StartMacroStopsAtStandstill))]
    public Task StartMacroStopsTheJob(string stopCode, int codeLine, (int, int) lines, int stopCodes, Action<JsonObject> changeModel) =>
        RunStartMacroAsync(stopCode, codeLine, lines, stopCodes, changeModel, false);

    [TestCaseSource(nameof(StartMacroStopsWhileMovesAreQueued))]
    public Task StartMacroStopsTheJobWhileMovesAreQueued(string stopCode, int codeLine, (int, int) lines, int stopCodes, Action<JsonObject> changeModel) =>
        RunStartMacroAsync(stopCode, codeLine, lines, stopCodes, changeModel, true);

    private async Task RunStartMacroAsync(string stopCode, int codeLine, (int, int) lines, int stopCodes, Action<JsonObject> changeModel, bool movesQueued)
    {
        await StartAsync(changeModel);
        WriteExcerpt("sys/start.g", codeLine, stopCode, lines);
        if (movesQueued)
        {
            HoldFirstCallOfStopCodes(stopCode);
        }
        await StartJobAsync();
        await WaitForJobEndAsync();
        await Invariants.AssertEndStoppedByCodeAsync(JobFile, null);
        AssertStopped(stopCode, stopCodes);
    }

    /// <summary>
    /// The lab check of JP1 on 2026-11-30: the whole start.g of the pin refuses the job at :56-60 after a failed quick self-test, and stop.g runs as a
    /// macro of the M0 on top of start.g, the M99 ends start.g and the job ends. By then the reader of start.g may have read ahead to the if of :78. Its
    /// flush (CodeFile.cs:544) waits for the channel lock in the Firmware stage (Pipelines/Firmware.cs:35-38, LinkInterface.cs:283-291) while the abort
    /// request of the M99 pops start.g under that lock (LinkService.cs:1000-1006), and then logs <see cref="FlushFallbackWarning"/> (Processor.cs:761).
    /// The printer logged it in each of its six runs, the fake firmware only now and then. It is harmless: the flush falls back to the base level and
    /// the reader returns null for the aborted file (CodeFile.cs:544), so it is the one warning this case allows
    /// </summary>
    [Test]
    public async Task StartGRefusesTheJobAsInTheLab()
    {
        await StartAsync(model => model["global"]!["self_test_failed"]![0] = "lab JP1");
        await StartJobAsync();
        await WaitForJobEndAsync();
        await Invariants.AssertEndStoppedByCodeAsync(JobFile, null);
        AssertStopped("M0", 1, FlushFallbackWarning);
        Assert.That(ExecutedCodes(CodeChannel.File), Has.One.StartsWith("M118 P0 S{\"Error: self-test failed (\""), "start.g did not refuse the job at :56-60");
    }

    /// <summary>
    /// Warning of a flush whose stack level DSF has popped while the flush waited for the channel lock (Processor.cs:737, :761)
    /// </summary>
    private const string FlushFallbackWarning = "Failed to find suitable stack level for flush request, falling back to current one";

    /// <summary>
    /// print/prepare.g, called from the start G-code of the job (sys/meltingplot/print_start:8 and the slicer profiles), refuses the job: stop code, its
    /// line in the pin, the lines of the excerpt, the number of stop codes that run and the change of the object model when the job calls prepare.g
    /// </summary>
    private static IEnumerable<object?[]> PrepareMacroStops()
    {
        // prepare.g:59-62, the door switches are not confirmed on the re-read
        yield return ["M0", 61, (59, 62), 1, (Action<FakeObjectModel>)(model => model.Set("global.door_left_switch_checked", 0))];
        // prepare.g:67-72, the machine does not reach automatic mode within 11 s
        yield return ["M0", 71, (67, 72), 1, (Action<FakeObjectModel>)(model => model.Set("global.machine_mode", "manual"))];
        // prepare.g:75-78, automatic mode is not confirmed on the re-read
        yield return ["M0", 77, (75, 78), 1, (Action<FakeObjectModel>)(model => model.Set("global.machine_mode", "manual"))];
        // prepare.g:105-113, G29 fails twice (the test fails both G29)
        yield return ["M0", 112, (105, 113), 1, null];
        // prepare.g:14-21 without the simulation guard of :13, the machine is not in automatic mode
        yield return ["M2", 16, (14, 21), 2, (Action<FakeObjectModel>)(model => model.Set("global.machine_mode", "manual"))];
    }

    private static IEnumerable<TestCaseData> PrepareMacroStopsAtStandstill() =>
        PrepareMacroStops().Select(item => new TestCaseData(item).SetName($"PrepareGStopsAtStandstill({item[0]} at prepare.g:{item[1]})"));

    private static IEnumerable<TestCaseData> PrepareMacroStopsWhileMovesAreQueued() =>
        PrepareMacroStops().Select(item => new TestCaseData(item).SetName($"PrepareGStopsWhileMovesAreQueued({item[0]} at prepare.g:{item[1]})"));

    /// <summary>
    /// Call of print/prepare.g in the scenario job, as in print_start:8. It follows the M400 after the moves to the start position, which changes the
    /// object model for the scenario, so that start.g and the tool change macros (door check, automatic mode) run with the state of the lab printer
    /// </summary>
    private const string PrepareCall = "M98 P\"0:/sys/meltingplot/print/prepare.g\"";

    [TestCaseSource(nameof(PrepareMacroStopsAtStandstill))]
    public Task PrepareMacroStopsTheJob(string stopCode, int codeLine, (int, int) lines, int stopCodes, Action<FakeObjectModel>? changeModel) =>
        RunPrepareMacroAsync(stopCode, codeLine, lines, stopCodes, changeModel, false);

    [TestCaseSource(nameof(PrepareMacroStopsWhileMovesAreQueued))]
    public Task PrepareMacroStopsTheJobWhileMovesAreQueued(string stopCode, int codeLine, (int, int) lines, int stopCodes, Action<FakeObjectModel>? changeModel) =>
        RunPrepareMacroAsync(stopCode, codeLine, lines, stopCodes, changeModel, true);

    private async Task RunPrepareMacroAsync(string stopCode, int codeLine, (int, int) lines, int stopCodes, Action<FakeObjectModel>? changeModel, bool movesQueued)
    {
        await StartAsync();
        WriteExcerpt("sys/meltingplot/print/prepare.g", codeLine, stopCode, lines);
        Firmware.OnCode("M400", code =>
        {
            if (code.Channel == CodeChannel.File && !code.IsFromMacro)
            {
                changeModel?.Invoke(Firmware.ObjectModel);
            }
            return null;
        });
        Firmware.OnCode("G29", _ => FakeReply.Error("Z probe was not triggered during probing move"));
        Firmware.OnCode("G32", _ => FakeReply.Ok());
        if (movesQueued)
        {
            HoldFirstCallOfStopCodes(stopCode);
        }
        string job = JobContent.Replace("M400\n", $"M400\n{PrepareCall}\n");
        await StartJobAsync(job);
        await WaitForJobEndAsync();
        await Invariants.AssertEndStoppedByCodeAsync(JobFile, job.IndexOf(PrepareCall, StringComparison.Ordinal));
        AssertStopped(stopCode, stopCodes);
    }

    /// <summary>
    /// M0 in the job file itself after an M400, so at standstill: it stops the print in its first call, runs stop.g as its macro and runs once
    /// </summary>
    [Test]
    public Task StopCodeInTheJobFileAtStandstill() => RunStopCodeInTheJobFileAsync(false);

    /// <summary>
    /// The same M0 waiting for queued moves first runs stop.g as its macro and once as well
    /// </summary>
    [Test]
    public Task StopCodeInTheJobFileWhileMovesAreQueued() => RunStopCodeInTheJobFileAsync(true);

    private async Task RunStopCodeInTheJobFileAsync(bool movesQueued)
    {
        await StartAsync();
        if (movesQueued)
        {
            HoldFirstCallOfStopCodes("M0");
        }
        string job = JobContent.Replace("M400\n", "M400\nM0\n");
        await StartJobAsync(job);
        await WaitForJobEndAsync();
        await Invariants.AssertEndStoppedByCodeAsync(JobFile, job.IndexOf("M0\n", StringComparison.Ordinal));
        AssertStopped("M0", 1);
    }

    /// <summary>
    /// Let the first call of each stop code on File return "not finished", as DoSync does while moves are queued (GCodes2.cpp:823-826)
    /// </summary>
    private void HoldFirstCallOfStopCodes(string stopCode)
    {
        HashSet<FakeCode> held = [];
        Firmware.OnCode(stopCode, code => (code.Channel == CodeChannel.File && held.Add(code)) ? FakeReply.NotFinished : null);
    }

    /// <summary>
    /// The stop codes ran on File, stop.g ran once on File as a macro of the stop code, RRF finished the print, the job did not get to its end and DSF
    /// logged no warning or error except the failed G29 of the test and <paramref name="allowedWarning"/>
    /// </summary>
    private void AssertStopped(string stopCode, int stopCodes, string? allowedWarning = null)
    {
        Assert.Multiple(() =>
        {
            Assert.That(ExecutedCodes(CodeChannel.File).Count(code => code == stopCode), Is.EqualTo(stopCodes), $"{stopCode} did not run {stopCodes} time(s)");
            FakePacket[] macros = [.. Firmware.GetSentPackets().Where(packet => packet.Request == Request.ExecuteMacro && packet.Channel == CodeChannel.File)];
            Assert.That(macros.First().Text, Is.EqualTo("start.g"));
            Assert.That(macros.Where(packet => packet.Text == "stop.g").Select(packet => packet.IsFromCode), Is.EqualTo(new[] { true }), "stop.g did not run once as a macro of the stop code");
            Assert.That(Messages, Has.One.StartsWith("Finished printing file 0:/gcodes/" + JobFile));
            Assert.That(Messages, Has.One.EqualTo("Finished job file"));
            Assert.That(Messages, Has.None.EqualTo(JobEndEcho));
            Assert.That(Log.Entries.Where(entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Warning && !entry.Message.StartsWith("G29: ", StringComparison.Ordinal) &&
                    !(entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning && entry.Message == allowedWarning))
                .Select(entry => entry.ToString()), Is.Empty, "Warnings or errors other than the failed G29 of the test");
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }
}
