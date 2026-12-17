using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace EveSharper.Launcher;

// A Windows job that ends with the launcher: it is made with "kill on job close", and only this process holds its handle,
// so when the launcher ends in any way (closed, killed, crashed) Windows closes the handle and ends every process in the
// job. A start-client the launcher runs goes into it, and so do the processes it starts (its relay and EVE, each also in
// start-client's own job, which nests in this one). A force-closed launcher so never leaves EVE and its relay running with
// no owner while the folder looks idle; the permissions such a start-client gave are taken back by the next start-client
// from the folder, as Sharper does for any start-client that was stopped hard.
internal static class LauncherJob
{
    static readonly object gate = new();
    static SafeFileHandle? job;

    // Puts a process the launcher just started into the job. It is put in before it has started anything: a .NET
    // start-client takes far longer to load than this takes. A process that cannot be tied to the launcher is ended.
    internal static void Hold(Process process)
    {
        if (!OperatingSystem.IsWindows()) return;
        int error = 0;
        lock (gate)
        {
            job ??= Create();
            if (!AssignProcessToJobObject(job, process.Handle)) error = Marshal.GetLastWin32Error();
        }
        if (error == 0) return;
        try { process.Kill(entireProcessTree: true); } catch (Exception kill) when (kill is InvalidOperationException or Win32Exception) { }
        throw new IOException($"Windows could not tie {Path.GetFileName(process.StartInfo.FileName)} to the launcher, so it was ended: {new Win32Exception(error).Message}");
    }

    static SafeFileHandle Create()
    {
        var handle = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Windows could not make the launcher's job: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        // The x64 JOBOBJECT_EXTENDED_LIMIT_INFORMATION (144 bytes); BasicLimitInformation.LimitFlags is at offset 16.
        var limits = new byte[144];
        BitConverter.GetBytes(KillOnJobClose).CopyTo(limits, 16);
        if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, limits, limits.Length))
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException("Windows could not make the launcher's job end with it: " + new Win32Exception(error).Message);
        }
        return handle;
    }

    const uint KillOnJobClose = 0x2000;
    const int JobObjectExtendedLimitInformation = 9;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int type, byte[] information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}
