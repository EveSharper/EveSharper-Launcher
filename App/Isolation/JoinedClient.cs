using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;

namespace EveSharper.Launcher;

[SupportedOSPlatform("windows")]
internal sealed class JoinedClient
{
    readonly TaskCompletionSource disconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly LocalPlaySession session;
    public Task Completion { get; }

    internal JoinedClient(LocalPlaySession session, FileStream clientLock)
    {
        this.session = session;
        Completion = Observe(clientLock);
    }

    public Task<bool> LaunchAnother(CancellationToken token) => session.LaunchAnother([], token);

    async Task Observe(FileStream clientLock)
    {
        using (clientLock)
        {
            try { await Task.WhenAny(session.Completion, disconnect.Task); }
            finally { await session.DisposeAsync(); }
        }
    }

    public Task Close()
    {
        disconnect.TrySetResult();
        return Completion;
    }
}
