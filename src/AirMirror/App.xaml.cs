using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace AirMirror;

public partial class App : Application
{
    // Per-session mutex: a second launch (shortcut clicked twice) must not spawn a
    // second engine, which would fight the first one over ports 47100-47102 and 5353.
    private Mutex? _singleInstance;
    private bool _ownsSingleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);

        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.Handled = true;
        };

        if (e.Args.Length > 0 && e.Args[0].Equals("--selftest", StringComparison.OrdinalIgnoreCase))
        {
            Shutdown(SelfTest.Run());
            return;
        }

        _singleInstance = new Mutex(initiallyOwned: true, @"Local\AirMirror.SingleInstance",
            out _ownsSingleInstance);

        if (!_ownsSingleInstance)
        {
            MessageBox.Show(
                "AirMirror is already running. Use the window that is already open.",
                "AirMirror", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        new MainWindow().Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstance)
        {
            try
            {
                _singleInstance?.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // The mutex was already released.
            }
        }

        _singleInstance?.Dispose();
        _singleInstance = null;
        base.OnExit(e);
    }

    private static void WriteCrashLog(Exception? ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AirMirror");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:u}] {ex}{Environment.NewLine}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // A crash log must never bring the application down.
        }
    }
}
