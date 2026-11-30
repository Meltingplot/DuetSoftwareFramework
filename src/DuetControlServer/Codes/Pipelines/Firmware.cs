using DuetAPI;
using DuetControlServer.Commands;
using DuetControlServer.Files;
using DuetControlServer.Link;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DuetControlServer.Codes.Pipelines;

/// <summary>
/// Dummy stage for codes ready to be sent to the firmware.
/// This class is not used by the pipeline itself but indirectly from the SPI channel processor
/// </summary>
/// <seealso cref="Link.Channel.Processor"/>
/// <param name="channelProcessor">Channel processor</param>
/// <param name="codeProcessor">Code processor</param>
/// <param name="linkInterface">Link interface</param>
/// <param name="settings">Application settings</param>
/// <param name="lifetime">Application lifetime</param>
public sealed class Firmware(
    ChannelProcessor channelProcessor,
    CodeProcessor codeProcessor,
    LinkInterface linkInterface,
    IHostApplicationLifetime lifetime,
    IOptions<Settings> settings) : PipelineBase(PipelineStage.Firmware, channelProcessor, codeProcessor, lifetime, settings)
{
    /// <inheritdoc />
    public override ValueTask<bool> FlushAsync(bool flushAll, CancellationToken cancellationToken = default)
    {
        return linkInterface.FlushAsync(ChannelProcessor.Channel, flushAll, cancellationToken);
    }

    /// <inheritdoc />
    public override ValueTask<bool> FlushAsync(CodeFile file, CancellationToken cancellationToken = default)
    {
        return linkInterface.FlushAsync(file, cancellationToken);
    }

    /// <inheritdoc />
    public override ValueTask<bool> FlushAsync(Code code, CancellationToken cancellationToken = default)
    {
        return linkInterface.FlushAsync(code, cancellationToken);
    }

    /// <inheritdoc />
    public override ValueTask ProcessCodeAsync(PipelineStackItem stackItem, Code code) => ValueTask.CompletedTask;

    /// <summary>
    /// Commanded motion system of the current stack level, mirroring RRF's GCodeMachineState::GetCommandedQueue (GCodeMachineState.h:294).
    /// RRF copies it into a state it pushes (GCodeMachineState.cpp:67), and only the top state runs codes, so a level without an M596 of its own
    /// has the motion system of the level below. DSF handles an executed M596 after RRF has gone on, so the level below may get it only after
    /// a macro has been pushed on top of it
    /// </summary>
    public int CommandedQueue
    {
        get
        {
            lock (_stack)
            {
                foreach (PipelineStackItem stackItem in _stack)
                {
                    if (stackItem.CommandedQueue is int queueNumber)
                    {
                        return queueNumber;
                    }
                }
            }

            // Queue2 starts with motion system 1, the others with 0 (RRF GCodes.cpp:117, GCodeMachineState.cpp:33)
            return (ChannelProcessor.Channel == CodeChannel.Queue2) ? 1 : 0;
        }
    }

    /// <summary>
    /// Set the commanded motion system of the stack level that runs a given file after M596 was executed in it.
    /// Nothing changes if that level is gone, because RRF has discarded the state of a macro together with its M596
    /// </summary>
    /// <param name="file">File of the M596 or null if it was not read from a file</param>
    /// <param name="queueNumber">New commanded motion system number</param>
    public void SetCommandedQueue(CodeFile? file, int queueNumber)
    {
        lock (_stack)
        {
            foreach (PipelineStackItem stackItem in _stack)
            {
                if (stackItem.File == file)
                {
                    stackItem.CommandedQueue = queueNumber;
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Copy the commanded motion systems from another channel level by level when the file input reader is forked (GCodeMachineState.cpp:125)
    /// </summary>
    /// <param name="other">Firmware stage of the channel to copy from</param>
    public void CopyCommandedQueuesFrom(Firmware other)
    {
        lock (_stack)
        {
            lock (other._stack)
            {
                foreach ((PipelineStackItem stackItem, PipelineStackItem otherStackItem) in _stack.Reverse().Zip(other._stack.Reverse()))
                {
                    stackItem.CommandedQueue = otherStackItem.CommandedQueue;
                }
            }
        }
    }
}
