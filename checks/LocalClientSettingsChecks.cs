using System.Text;
using EveSharper.Launcher;

internal static class LocalClientSettingsChecks
{
    public static void Run(string temp)
    {
        string package = Directory.CreateDirectory(Path.Combine(temp, "config-package")).FullName;
        var file = Path.Combine(package, "appsettings.json");
        File.WriteAllText(file, "{}");
        if (LocalClientSettings.FromPackage(package) != null) throw new Exception("Legacy package selected the local profile.");
        File.WriteAllText(file, """{"EveSharper":{"LocalPlaintext":true}}""");
        var profile = LocalClientSettings.FromPackage(package) ?? throw new Exception("Missing local profile.");
        if (profile.CryptoPack != "Placebo") throw new Exception("Lost the legacy local package's crypto selection.");
        string client = Path.Combine(temp, "config-client");
        string tq = Directory.CreateDirectory(Path.Combine(client, "tq")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(tq, "cache")).FullName;
        string prefs = Path.Combine(cache, "prefs.ini");
        byte[] comment = Encoding.Latin1.GetBytes("; café\n");
        File.WriteAllBytes(prefs, [..comment, .."languageID=EN\nCHATSERVER_DISABLE_TLS=0\nchatserver_disable_tls=0\n"u8]);
        var stale = Directory.CreateDirectory(Path.Combine(tq, "settings_EveSharper")).FullName;
        var staleFile = Path.Combine(stale, "prefs.ini");
        File.WriteAllText(staleFile, "keep=mine");
        profile.ApplyPreferences(client);
        var expected = "; café\nlanguageID=EN\nchatserver_disable_tls=1\nbreakpadUpload=0\nsentry_io_dsn=http://local@127.0.0.1:26002/1\n";
        if (!File.ReadAllBytes(prefs).SequenceEqual(Encoding.Latin1.GetBytes(expected))) throw new Exception("Incorrect active prefs.");
        string common = Path.Combine(tq, "common.ini");
        if (!File.ReadAllLines(common).SequenceEqual(["server=127.0.0.1", "cryptoPack=Placebo"])) throw new Exception("Incorrect boot overlay.");
        var timestamp = File.GetLastWriteTimeUtc(prefs);
        profile.ApplyPreferences(client);
        if (File.GetLastWriteTimeUtc(prefs) != timestamp || File.ReadAllText(staleFile) != "keep=mine") throw new Exception("Unnecessary prefs write.");
        File.WriteAllText(file, """{"EveSharper":{"LocalPlaintext":true},"Launcher":{"ClientCryptoPack":"CryptoAPI"}}""");
        LocalClientSettings.FromPackage(package)!.ApplyPreferences(client);
        if (!File.ReadAllLines(common).Contains("cryptoPack=CryptoAPI")) throw new Exception("Ignored server crypto selection.");
        File.WriteAllText(file, """{"EveSharper":{"LocalPlaintext":true},"Launcher":{"ClientCryptoPack":"unknown"}}""");
        try { LocalClientSettings.FromPackage(package); throw new Exception("Accepted unsupported crypto pack."); }
        catch (InvalidDataException) { }
        File.WriteAllText(file, """{"EveSharper":{"UseTls":false},"Launcher":{"ClientCryptoPack":"CryptoAPI"}}""");
        if (LocalClientSettings.FromPackage(package) is not { ExplicitTlsSetting: true, CryptoPack: "CryptoAPI" })
            throw new Exception("Explicit server transport was ignored.");
        File.WriteAllText(file, """{"EveSharper":{"UseTls":true,"LocalPlaintext":true}}""");
        if (LocalClientSettings.FromPackage(package) != null) throw new Exception("Legacy flag downgraded explicit TLS.");
    }
}
