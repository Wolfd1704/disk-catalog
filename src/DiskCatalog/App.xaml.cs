using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using DiskCatalog.Services;
using DiskCatalog.Views;

namespace DiskCatalog;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\DiskCatalog.SingleInstance", out var created);
        if (!created)
        {
            MessageBox.Show("Каталогизатор дисков уже запущен.", "Каталогизатор дисков",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        ShutdownMode = ShutdownMode.OnMainWindowClose;

        try
        {
            var dbPath = CatalogPaths.Resolve(e.Args);
            var database = new CatalogDatabase(dbPath);
            database.Initialize();

            var window = new MainWindow(database);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось запустить программу.\n\n" + ex.Message,
                "Каталогизатор дисков", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        try
        {
            Dialogs.Error(MainWindow, "Непредвиденная ошибка", e.Exception.Message);
        }
        catch
        {
            MessageBox.Show(e.Exception.Message, "Непредвиденная ошибка");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
