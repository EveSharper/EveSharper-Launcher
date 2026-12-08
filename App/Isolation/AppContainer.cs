using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace EveSharper.Launcher;

// Each Play session has its own kill-on-close job. Both children are put in
// the job before their first instruction, using a token with zero capabilities.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class AppContainer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Capabilities { public IntPtr Sid, Groups; public uint Count, Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct Startup
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X,Y,XSize,YSize,XChars,YChars,Fill,Flags;
        public ushort Show, Count;
        public IntPtr Reserved2, Input, Output, Error, Attributes;
    }
    [StructLayout(LayoutKind.Sequential)] struct Created { public IntPtr Process,Thread; public int Pid,Tid; }
    [DllImport("userenv", CharSet=CharSet.Unicode)] static extern int CreateAppContainerProfile(string name,string display,string description,IntPtr groups,int count,out IntPtr sid);
    [DllImport("userenv", CharSet=CharSet.Unicode)] static extern int DeriveAppContainerSidFromAppContainerName(string name,out IntPtr sid);
    [DllImport("userenv", CharSet=CharSet.Unicode)] static extern int GetAppContainerFolderPath(string sid,out IntPtr path);
    [DllImport("advapi32")] static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("kernel32", SetLastError=true)] static extern SafeFileHandle CreateJobObjectW(IntPtr attributes,IntPtr name);
    [DllImport("kernel32", SetLastError=true)] static extern bool SetInformationJobObject(SafeFileHandle job,int type,byte[] buffer,int length);
    [DllImport("kernel32", SetLastError=true)] static extern bool AssignProcessToJobObject(SafeFileHandle job,IntPtr process);
    [DllImport("kernel32", SetLastError=true)] static extern bool InitializeProcThreadAttributeList(IntPtr list,int count,int flags,ref nuint size);
    [DllImport("kernel32", SetLastError=true)] static extern bool UpdateProcThreadAttribute(IntPtr list,uint flags,nuint key,ref Capabilities caps,nuint size,IntPtr previous,IntPtr returned);
    [DllImport("kernel32")] static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CreateProcessW(string exe,StringBuilder args,IntPtr pa,IntPtr ta,bool inherit,uint flags,IntPtr environment,string cwd,ref Startup startup,out Created process);
    [DllImport("kernel32", SetLastError=true)] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32")] static extern bool TerminateProcess(IntPtr process,uint code);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);

    IntPtr sid;
    readonly SafeFileHandle job;
    internal SecurityIdentifier Identity { get; }
    internal string Folder { get; }
    internal AppContainer(string world)
    {
        if (IntPtr.Size != 8) throw new PlatformNotSupportedException("Local EVE requires the 64-bit launcher.");
        string name = "EveSharper.Client." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(world)).ToUpperInvariant())))[..24];
        int hr = CreateAppContainerProfile(name,"EveSharper client","Local EVE game",0,0,out sid);
        if (hr == unchecked((int)0x800700B7)) hr = DeriveAppContainerSidFromAppContainerName(name,out sid);
        Marshal.ThrowExceptionForHR(hr);
        job = CreateJobObjectW(0,0);
        try
        {
            if (job.IsInvalid) throw new Win32Exception();
            Identity = new SecurityIdentifier(sid);
            Marshal.ThrowExceptionForHR(GetAppContainerFolderPath(Identity.Value,out var folder));
            try { Folder = Marshal.PtrToStringUni(folder)!; } finally { Marshal.FreeCoTaskMem(folder); }
            // x64 JOBOBJECT_EXTENDED_LIMIT_INFORMATION, LimitFlags in its basic limits.
            byte[] limits = new byte[144];
            BitConverter.GetBytes(0x2000).CopyTo(limits,16);
            if (!SetInformationJobObject(job,9,limits,limits.Length)) throw new Win32Exception();
        }
        catch { Dispose(); throw; }
    }

    internal Process Start(string exe, IEnumerable<string> args, string directory, Dictionary<string,string> extra)
    {
        var env = new SortedDictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[]{"SystemRoot","WINDIR","SystemDrive","ComSpec","PROCESSOR_ARCHITECTURE","ProgramData","ProgramFiles","ProgramFiles(x86)","ProgramW6432","CommonProgramFiles","PUBLIC","OS"})
            if (Environment.GetEnvironmentVariable(key) is { } value) env[key] = value;
        env["Path"] = Environment.SystemDirectory;
        foreach (var key in new[]{"USERPROFILE","LOCALAPPDATA","APPDATA","TEMP","TMP"}) env[key] = Folder;
        foreach (var pair in extra) env[pair.Key] = pair.Value;
        var environment = Marshal.StringToHGlobalUni(string.Join('\0', env.Select(p => p.Key+"="+p.Value))+"\0");
        nuint size = 0;
        InitializeProcThreadAttributeList(0,1,0,ref size);
        var list = Marshal.AllocHGlobal(checked((int)size));
        bool initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(list,1,0,ref size)) throw new Win32Exception();
            initialized = true;
            var caps = new Capabilities { Sid = sid };
            if (!UpdateProcThreadAttribute(list,0,0x20009,ref caps,(nuint)Marshal.SizeOf<Capabilities>(),0,0)) throw new Win32Exception();
            var startup = new Startup { Size=Marshal.SizeOf<Startup>(), Attributes=list };
            // Executables and our fixed switches/paths cannot contain a quote, NUL or a trailing directory separator.
            static string Quote(string s) => s.IndexOfAny(['"','\0']) < 0 && !s.EndsWith('\\') ? "\"" + s + "\"" : throw new InvalidDataException("Invalid child argument.");
            var command = new StringBuilder(string.Join(' ',args.Prepend(exe).Select(Quote)));
            if (!CreateProcessW(exe,command,0,0,false,0x08080404,environment,directory,ref startup,out var child)) throw new Win32Exception();
            try
            {
                if (!AssignProcessToJobObject(job,child.Process)) throw new Win32Exception();
                var result = Process.GetProcessById(child.Pid);
                try
                {
                    _ = result.Handle; // Pin this process identity before allowing it to run.
                    if (ResumeThread(child.Thread) == uint.MaxValue) throw new Win32Exception();
                    return result;
                }
                catch { result.Dispose(); throw; }
            }
            catch { TerminateProcess(child.Process,1); throw; }
            finally { CloseHandle(child.Thread); CloseHandle(child.Process); }
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list); Marshal.FreeHGlobal(environment);
        }
    }

    public void Dispose()
    {
        job.Dispose();
        if (sid != 0) { FreeSid(sid); sid = 0; }
    }
}
