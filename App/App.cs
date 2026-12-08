using System.Windows;

namespace EveSharper.Launcher;

internal sealed class App : Application
{
    [STAThread]
    static void Main()
    {
        new App().Run(new Shell());
    }
}
