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
        if (args.Length > 0 && args[0] == "--world-gateway")
        {
            try { return RunGateway(args).GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        if (args is ["--verify-bundle"])
        {
            try { VerifyBundle(); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        if (LauncherUpdates.ForUser().StartInstalled(args)) return 0;
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    static async Task<int> RunGateway(string[] args)
    {
        if (args.Length is not (4 or 6) || !System.Net.IPAddress.TryParse(args[1], out var bind) ||
            !ushort.TryParse(args[2], out var port) || port == 0)
            throw new ArgumentException("Use --world-gateway <listen-ip> <port> <Sharper appsettings.json> [certificate.pem private-key.pem].");
        var settings = LocalClientSettings.FromFile(args[3]) ?? throw new IOException("The backend must use the Sharper local connection profile.");
        using var pem = args.Length == 6 ? System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(args[4],args[5]) : null;
        // Schannel needs a key container for an imported PEM key. Disposing this temporary
        // certificate releases its key without installing a root certificate on the player's PC.
        using var certificate = pem != null && OperatingSystem.IsWindows()
            ? new System.Security.Cryptography.X509Certificates.X509Certificate2(pem.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12)) : null;
        using var lifetime = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        await using var gateway = new WorldGateway(bind,port,settings.CryptoPack,certificate ?? pem);
        try { await Task.Delay(Timeout.Infinite,lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        return 0;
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
        if (archive.Entries.Any(e => e.FullName.StartsWith("postgres/", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("PostgreSQL belongs in the server package.");
        foreach (var name in new[] { "dotnet/dotnet.exe", "dotnet/shared/Microsoft.NETCore.App/10.0.14/coreclr.dll",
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
