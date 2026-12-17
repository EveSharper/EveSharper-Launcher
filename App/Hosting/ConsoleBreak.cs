using System.IO;
using System.Runtime.InteropServices;

namespace EveSharper.Launcher;

// Ctrl+Break to one of Sharper's start-clients. Each start-client runs with a console of its own, so the event reaches that
// start-client alone: it closes its EVE client and takes its permissions back (the first start-client from a folder closes
// every client that joined its relay). A process sends the event by attaching to the target's console, which would also
// detach the launcher from its own terminal, so a small helper (the launcher run with Argument) sends it.
internal static class ConsoleBreak
{
    internal const string Argument = "--ctrl-break";

    // The helper's command line: the launcher's own program file (the single-file exe), or through dotnet the launcher's dll
    // beside it when the launcher runs as a dll. A single-file exe has no assembly file, so no Assembly.Location is read.
    internal static Command For(int processId)
    {
        string self = Environment.ProcessPath ?? throw new IOException("The launcher cannot find its own program file.");
        string id = processId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? new(self, [Path.Combine(AppContext.BaseDirectory, typeof(ConsoleBreak).Assembly.GetName().Name + ".dll"), Argument, id])
            : new(self, [Argument, id]);
    }

    // Runs in the helper: 0 once the event is sent, 3 when the process has no console to attach to, 4 when sending failed.
    internal static int Send(int processId)
    {
        FreeConsole();
        if (!AttachConsole(processId)) return 3;
        // The event reaches every process on that console, this helper too, which ignores it.
        SetConsoleCtrlHandler(Ignore, true);
        return GenerateConsoleCtrlEvent(CtrlBreakEvent, 0) ? 0 : 4;
    }

    const uint CtrlBreakEvent = 1;
    delegate bool Handler(uint controlType);
    static readonly Handler Ignore = _ => true;
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(Handler handler, bool add);
    [DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);
}
