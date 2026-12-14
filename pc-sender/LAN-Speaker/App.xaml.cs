using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace LanSpeaker;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        base.OnExit(e);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        // Background networking/capture tasks must never take the process down.
        e.SetObserved();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Defensive last line: report instead of crashing. Protocol/parse errors are
        // handled earlier and never reach this handler.
        e.Handled = true;
        try
        {
            MessageBox.Show(
                $"LAN-Speaker hit an unexpected UI error:\n\n{e.Exception.Message}",
                "LAN-Speaker",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Nothing more we can safely do.
        }
    }
}
