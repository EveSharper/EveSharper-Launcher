using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;

namespace EveSharper.Launcher;

[SupportedOSPlatform("windows")]
internal sealed class JoinedClient
{
    readonly CancellationTokenSource disconnect = new();
    public Task Completion { get; }

    internal JoinedClient(LocalPlaySession session, FileStream clientLock)
    {
        Completion = Observe(session, clientLock);
    }

    async Task Observe(LocalPlaySession session, FileStream clientLock)
    {
        using (clientLock)
        using (disconnect)
        {
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = disconnect.Token.Register(() => requested.TrySetResult());
            try { await Task.WhenAny(session.Completion, requested.Task); }
            finally { await session.DisposeAsync(); }
        }
    }

    public Task Close()
    {
        if (!Completion.IsCompleted) disconnect.Cancel();
        return Completion;
    }
}
