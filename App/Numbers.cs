using System.Globalization;

namespace EveSharper.Launcher;

// Every number the launcher shows, in the window and on the command line (sizes, speeds, percentages, times), is written
// with a decimal point and no digit grouping whatever the Windows locale, because the text around it is English:
// "0.15 of 33.19 GB · 9.5 MB/s", never "0,15 of 33,19 GB · 9,5 MB/s".
internal static class Numbers
{
    // Interpolated text with its numbers written the launcher's way.
    internal static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
