using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using Kestrel.Config;
using Kestrel.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;

namespace Kestrel;

public partial class App : Application
{
    private ServiceProvider? _services;
    private Mutex? _agentMutex;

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

        var agentRoot = KestrelConfigLoader.ResolveAgentRoot(e.Args);
        var mutexName = $"Local\\KestrelAgent_{ComputeAgentHash(agentRoot)}";
        _agentMutex = new Mutex(initiallyOwned: true, name: mutexName, out var createdNew);
        if (!createdNew)
        {
            _agentMutex.Dispose();
            _agentMutex = null;
            MessageBox.Show(
                $"Another Kestrel instance is already running for:\n\n{agentRoot}\n\n" +
                "Pass a different agent folder path on the command line to run multiple agents simultaneously.",
                "KESTREL // INSTANCE ALREADY RUNNING",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            Shutdown(0);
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

        if (_agentMutex is not null)
        {
            try
            {
                _agentMutex.ReleaseMutex();
            }
            catch
            {
            }

            _agentMutex.Dispose();
            _agentMutex = null;
        }

        base.OnExit(e);
    }

    internal static string ComputeAgentHash(string agentRoot)
    {
        var normalized = System.IO.Path.TrimEndingDirectorySeparator(
            System.IO.Path.GetFullPath(agentRoot)).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..16];
    }
}
