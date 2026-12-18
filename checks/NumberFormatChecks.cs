using System.Globalization;
using EveSharper.Launcher;

// The numbers the launcher shows in the window and on the command line (sizes, speeds, step times) are written with a
// decimal point whatever the Windows locale. The checks write them under Danish settings, where the PC's own formatting
// gives decimal commas ("0,15 of 33,19 GB · 9,5 MB/s") and dotted times ("12.34.56").
internal static class NumberFormatChecks
{
    internal static void Run()
    {
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("da-DK");
            if (0.5.ToString() != "0,5") throw new Exception("The checks could not switch the number formatting to Danish.");
            Expect(new DownloadProgress(150_000_000, 33_192_502_857, 9_500_000, TimeSpan.FromMinutes(47)).Describe("EVE.zip"),
                "Downloading EVE.zip · 0.15 of 33.19 GB · 9.5 MB/s · 47 min left", "The download row");
            Expect(DownloadProgress.Size(1_500_000, 2_500_000), "1.5 of 2.5 MB", "A small download's size");
            Expect(PlayerAssets.Gigabytes(52_452_111_953), "52.5 GB", "The space check's size");
            Expect(ClientSession.Describe(TimeSpan.FromSeconds(1.5)), "1.5 seconds", "The client start limit");
            Expect(new StepRow("EVE client", null, new TimeSpan(1, 2, 3), StepState.Done).Says, "done in 1:02:03", "A finished step's row");
            var start = new DateTime(2026, 12, 18, 12, 34, 56);
            string table = string.Join('\n', InstallRun.Table([new StepRow("EVE client", start, TimeSpan.FromSeconds(75), StepState.Done)]));
            if (!table.Contains("12:34:56", StringComparison.Ordinal) || !table.Contains("1:15", StringComparison.Ordinal))
                throw new Exception($"The timing table is not written with colons under Danish settings:\n{table}");
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    static void Expect(string actual, string expected, string what)
    {
        if (actual != expected) throw new Exception($"{what} is not written with a decimal point under Danish settings: \"{actual}\", expected \"{expected}\".");
    }
}
