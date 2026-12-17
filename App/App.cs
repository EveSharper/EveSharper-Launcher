using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using System.IO;
using System.IO.Compression;

namespace EveSharper.Launcher;

public sealed partial class App : Application
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is [ConsoleBreak.Argument, var target])
            return int.TryParse(target, out int processId) ? ConsoleBreak.Send(processId) : 2;
        if (args.FirstOrDefault() == "--world-gateway")
        {
            Console.Error.WriteLine("Player connections are served by EveSharper.Host. Configure ExternalPlayerListener on the server.");
            return 2;
        }
        if (args is ["--verify-bundle"])
        {
            try { VerifyBundle(); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        if (Cli.Handles(args))
        {
            AttachTerminal();
            return Cli.Run(args);
        }
        if (LauncherUpdates.ForUser().StartInstalled(args)) return 0;
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    static void VerifyBundle()
    {
        var assembly = typeof(App).Assembly;
        Stream Resource(string name) => assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing launcher resource {name}.");
        if (!LauncherFeed.Installed().Configured) throw new InvalidDataException("Missing launcher release configuration.");
        // Loading the client archive's sources checks that the embedded client-archive.json names the pinned archive.
        if (PlayerAssets.Client.Sources.Count == 0) throw new InvalidDataException("Missing client archive sources.");
        foreach (var name in new[] { "retail-release.json", "ThirdPartyNotices.txt" })
        {
            using var resource = Resource(name);
            if (resource.Length == 0) throw new InvalidDataException($"Empty launcher resource {name}.");
        }
        using var support = Resource("player-support.zip");
        using var archive = new ZipArchive(support);
        if (archive.Entries.Any(e => e.FullName.StartsWith("postgres/", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The player runtime must not carry PostgreSQL; worlds run their database in Docker.");
        foreach (var name in new[] { "dotnet/dotnet.exe", "dotnet/shared/Microsoft.NETCore.App/10.0.14/coreclr.dll",
            "dotnet/shared/Microsoft.AspNetCore.App/10.0.14/Microsoft.AspNetCore.dll" })
            if (archive.GetEntry(name) is not { Length: > 0 }) throw new InvalidDataException($"Missing player runtime {name}.");
    }

    // The launcher is a window app with no console of its own. A command run from a terminal joins that terminal's
    // console also when its output goes into a pipeline (PowerShell's "| Out-Host"), so Ctrl+C there reaches it; the
    // streams the terminal redirected stay where they point, and the others write to the terminal.
    internal static void AttachTerminal()
    {
        int[] streams = [StdInput, StdOutput, StdError];
        var given = streams.Select(GetStdHandle).ToArray();
        if (!AttachConsole(AttachParentProcess)) return;
        for (int i = 0; i < streams.Length; i++)
            if (given[i] != 0 && given[i] != -1) SetStdHandle(streams[i], given[i]);
    }

    const int AttachParentProcess = -1, StdInput = -10, StdOutput = -11, StdError = -12;
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool AttachConsole(int processId);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern nint GetStdHandle(int stream);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool SetStdHandle(int stream, nint handle);

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new Shell();
        base.OnFrameworkInitializationCompleted();
    }
}
