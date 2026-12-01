using System;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes.Handlers;
using Code = DuetControlServer.Commands.Code;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Code handler of DCS that holds a code that matches in DSF, before the firmware gets it, until the test releases it. A code that is cancelled
/// meanwhile, e.g. by a pause of the job, ends as a cancelled code of the handler
/// </summary>
/// <param name="handler">Handler of DCS that processes the code afterwards</param>
/// <param name="match">Whether a code is held, checked until the release</param>
/// <param name="held">Completed when the first code is held</param>
/// <param name="release">Task that releases the held codes</param>
internal sealed class HoldingCodeHandler(ICodeHandler handler, Func<Code, bool> match, TaskCompletionSource held, Task release) : ICodeHandler
{
    public async ValueTask<Message?> ProcessAsync(Code code, CancellationToken cancellationToken)
    {
        if (!release.IsCompleted && match(code))
        {
            held.TrySetResult();
            await release.WaitAsync(cancellationToken);
        }
        return await handler.ProcessAsync(code, cancellationToken);
    }

    public ValueTask CodeExecutedAsync(Code code, CancellationToken cancellationToken) => handler.CodeExecutedAsync(code, cancellationToken);
}
