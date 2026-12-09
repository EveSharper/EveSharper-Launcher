using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using EveSharper.LocalPlay;

namespace EveSharper.Launcher;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class LocalProxy : IAsyncDisposable
{
    readonly Socket listener = new(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly HashSet<Task> clients = [];
    readonly Process? server;
    readonly WorldEndpoint? remote;
    readonly string folder;
    readonly Task accepting;
    internal string Endpoint { get; }
    internal Task Ready => ready.Task;

    [DllImport("kernel32",CharSet=CharSet.Unicode)]
    static extern uint GetShortPathNameW(string path,StringBuilder output,uint length);

    internal LocalProxy(SecurityIdentifier sid,Process? server, WorldEndpoint? remote)
    {
        this.server = server;
        this.remote = remote;
        if (server == null && remote == null) throw new ArgumentException("Missing world endpoint.");
        folder = Directory.CreateTempSubdirectory("es-").FullName;
        Endpoint = Path.Combine(folder,"s");
        try
        {
            if (Encoding.UTF8.GetByteCount(Endpoint) >= 108)
            {
                var shortPath = new StringBuilder(1024);
                uint length = GetShortPathNameW(folder,shortPath,1024);
                if (length > 0 && length < 1024) Endpoint = Path.Combine(shortPath.ToString(),"s");
            }
            if (Encoding.UTF8.GetByteCount(Endpoint) >= 108) throw new IOException("Windows needs a shorter local TEMP path for the game connection.");
            GrantDirectory(folder,sid,FileSystemRights.ReadAndExecute,false);
            listener.Bind(new UnixDomainSocketEndPoint(Endpoint));
            // Windows represents AF_UNIX sockets as reparse points. Set access on
            // this newly bound socket itself; the game cannot create files in its parent.
            RunAcl(Endpoint,"/L","/grant","*"+sid.Value+":(R,W)");
            listener.Listen(128);
            accepting = Accept();
        }
        catch { listener.Dispose(); CleanEndpoint(); stop.Dispose(); throw; }
    }

    internal static void GrantDirectory(string path,SecurityIdentifier sid,FileSystemRights rights,bool children)
    {
        var dir = new DirectoryInfo(path);
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("A game directory is a link: "+path);
        var acl = dir.GetAccessControl();
        var inherit = children ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        if (acl.GetAccessRules(true,true,typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
            .Any(r => r.IdentityReference.Equals(sid) && r.AccessControlType == AccessControlType.Allow &&
                (r.FileSystemRights & rights) == rights && (r.InheritanceFlags & inherit) == inherit &&
                r.PropagationFlags == PropagationFlags.None)) return;
        // Verify before propagating an ACE into a pre-existing tree.
        if (children) CheckTree(dir);
        acl.AddAccessRule(new FileSystemAccessRule(sid,rights,inherit,PropagationFlags.None,AccessControlType.Allow));
        dir.SetAccessControl(acl);
    }

    static void CheckTree(DirectoryInfo dir)
    {
        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("A game directory contains a link: "+entry.FullName);
            if (entry is DirectoryInfo sub) CheckTree(sub);
        }
    }

    internal static void RunAcl(string path,params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"icacls.exe")) {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
        info.ArgumentList.Add(path);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var p = Process.Start(info)!;
        var stdout = p.StandardOutput.ReadToEndAsync(); var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        Task.WaitAll(stdout,stderr);
        if (p.ExitCode != 0) throw new IOException("Could not set game permissions: "+stderr.Result+" "+stdout.Result, new Win32Exception(p.ExitCode));
    }

    internal static void SetWritableIntegrity(string path)
    {
        try { RunAcl(path, "/setintegritylevel", "(OI)(CI)L"); return; }
        catch (IOException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 5 })
        {
            // Secondary drives often give the creator Modify. Setting a mandatory
            // label requires WRITE_OWNER even when the caller already owns the folder.
            var dir = new DirectoryInfo(path);
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User;
            var acl = dir.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            if (owner == null || !owner.Equals(acl.GetOwner(typeof(SecurityIdentifier)))) throw;
            var right = new FileSystemAccessRule(owner, FileSystemRights.TakeOwnership, AccessControlType.Allow);
            var existing = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .Where(r => r.IdentityReference.Equals(owner) && r.AccessControlType == AccessControlType.Allow &&
                    r.InheritanceFlags == InheritanceFlags.None).ToArray();
            if (existing.Any(r => (r.FileSystemRights & FileSystemRights.TakeOwnership) != 0)) throw;
            acl.AddAccessRule(right);
            dir.SetAccessControl(acl);
            try { RunAcl(path, "/setintegritylevel", "(OI)(CI)L"); }
            finally
            {
                var current = dir.GetAccessControl(AccessControlSections.Access);
                current.RemoveAccessRule(right);
                foreach (var original in existing) current.AddAccessRule(original);
                dir.SetAccessControl(current);
            }
        }
    }

    async Task Accept()
    {
        var token = stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var socket = await listener.AcceptAsync(token).ConfigureAwait(false);
                clients.RemoveWhere(task => task.IsCompleted);
                if (clients.Count >= RelayWire.Limit + 1) { socket.Dispose(); continue; }
                clients.Add(Serve(socket,token));
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
        { if (!token.IsCancellationRequested) ready.TrySetException(ex); }
    }

    async Task Serve(Socket ipc,CancellationToken token)
    {
        using (ipc)
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var wire = new NetworkStream(ipc,false);
            int port = await RelayWire.ReadPort(wire,timeout.Token).ConfigureAwait(false);
            if (port == 0)
            {
                if (!ready.TrySetResult()) return;
                await wire.ReadAsync(new byte[1],token).ConfigureAwait(false);
                return;
            }
            if (!RelayWire.Ports.Contains(port) || server?.HasExited == true) return;
            if (remote != null)
            {
                using var connection = await remote.Open(port, timeout.Token).ConfigureAwait(false);
                await WorldEndpoint.Pump(wire, connection, token).ConfigureAwait(false);
                return;
            }
            using var upstream = new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp) { NoDelay=true };
            await upstream.ConnectAsync(RelayWire.HostAddress,port,timeout.Token).ConfigureAwait(false);
            await RelayWire.Bridge(ipc,upstream,token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Security.Authentication.AuthenticationException) { }
    }

    void CleanEndpoint()
    {
        File.Delete(Endpoint);
        Directory.Delete(folder,false);
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Dispose();
        await accepting.ConfigureAwait(false);
        await Task.WhenAll(clients).ConfigureAwait(false);
        CleanEndpoint();
        stop.Dispose();
    }
}
