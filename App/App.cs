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
        if (args is ["--verify-bundle"])
        {
            try { VerifyBundle(); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    static void VerifyBundle()
    {
        var assembly = typeof(App).Assembly;
        Stream Resource(string name) => assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing launcher resource {name}.");
        if (!ServerFeed.Installed().TrustConfigured) throw new InvalidDataException("Missing server release configuration.");
        foreach (var name in new[] { "Relay.EveSharper.LocalRelay.dll", "Relay.EveSharper.LocalRelay.deps.json",
            "Relay.EveSharper.LocalRelay.runtimeconfig.json", "retail-release.json", "ThirdPartyNotices.txt" })
        {
            using var resource = Resource(name);
            if (resource.Length == 0) throw new InvalidDataException($"Empty launcher resource {name}.");
        }
        using var support = Resource("player-support.zip");
        using var archive = new ZipArchive(support);
        foreach (var name in new[] { "postgres/bin/postgres.exe", "postgres/bin/initdb.exe", "postgres/bin/pg_ctl.exe",
            "dotnet/dotnet.exe", "dotnet/shared/Microsoft.NETCore.App/10.0.14/coreclr.dll",
            "dotnet/shared/Microsoft.AspNetCore.App/10.0.14/Microsoft.AspNetCore.dll" })
            if (archive.GetEntry(name) is not { Length: > 0 }) throw new InvalidDataException($"Missing player runtime {name}.");
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new Shell();
        base.OnFrameworkInitializationCompleted();
    }
}
