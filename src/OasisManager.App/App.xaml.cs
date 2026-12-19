using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using OasisManager.App.Services;
using OasisManager.App.ViewModels;
using Wpf.Ui.Appearance;

namespace OasisManager.App;

public partial class App : Application
{
    private MainViewModel _viewModel;
    private bool _crashHandled;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            ApplicationThemeManager.Apply(ApplicationTheme.Dark);

            var installDir = AppPaths.InstallDir;
            var dataRoot = AppPaths.DataRoot;
            AppPaths.EnsureDirectory(dataRoot);

            _viewModel = new MainViewModel(installDir, dataRoot, RunOnUi);
            var window = new MainWindow { DataContext = _viewModel };
            MainWindow = window;
            window.Show();

            _viewModel.Initialize();
        }
        catch (Exception ex)
        {
            CrashLogger.WriteCrash("Startup failure", ex);
            MessageBox.Show(
                "OasisManager could not start.\n\n" + ex.Message + "\n\nDetails were written to:\n" + AppPaths.CrashLogFile,
                "OasisManager", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>Marshals Manager events onto the UI thread. Runs inline when already on the UI thread.</summary>
    private static void RunOnUi(Action action)
    {
        if (action == null)
            return;

        var dispatcher = Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        HandleCrash("UI thread exception", e.Exception);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        HandleCrash("AppDomain exception", e.ExceptionObject as Exception);
    }

    private void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        CrashLogger.WriteCrash("Unobserved task exception", e.Exception);
    }

    private void HandleCrash(string source, Exception exception)
    {
        CrashLogger.WriteCrash(source, exception);
        try { _viewModel?.CrashShutdown(); } catch { /* ignore */ }

        if (_crashHandled)
            return;
        _crashHandled = true;

        try
        {
            MessageBox.Show(
                "OasisManager hit an unexpected error. The running OasisBot process was stopped.\n\n" +
                (exception?.Message ?? "") + "\n\nCrash details:\n" + AppPaths.CrashLogFile,
                "OasisManager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // ignore
        }

        Shutdown(2);
    }
}
