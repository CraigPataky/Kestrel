using System.Windows;
using Kestrel.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;

namespace Kestrel;

public partial class App : Application
{
    private ServiceProvider? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            // Throws WebView2RuntimeNotFoundException if missing
            _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(
                "Microsoft Edge WebView2 Runtime (x64) is required to run Kestrel.\n\n" +
                "Download the Evergreen Standalone Installer from Microsoft and restart.",
                "KESTREL // MISSING RUNTIME",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        base.OnStartup(e);

        _services = KestrelServiceRegistration.BuildServiceProvider(e.Args);
        MainWindow = _services.GetRequiredService<MainWindow>();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        _services = null;
        base.OnExit(e);
    }
}
