using System;
using System.ComponentModel;
using System.Windows;
using OasisManager.App.Services;
using OasisManager.App.ViewModels;
using Wpf.Ui.Controls;

namespace OasisManager.App;

public partial class MainWindow : FluentWindow
{
    private MainViewModel _viewModel;
    private BotWindowEmbedder _embedder;
    private bool _allowClose;
    private bool _shutdownStarted;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.PageChanged -= OnPageChanged;
            _viewModel.ExitRequested -= OnExitRequested;
        }

        _viewModel = e.NewValue as MainViewModel;
        if (_viewModel == null)
            return;

        _viewModel.PageChanged += OnPageChanged;
        _viewModel.ExitRequested += OnExitRequested;

        try
        {
            _embedder = new BotWindowEmbedder(OriginalBotPage.Host, msg => _viewModel.Log.Info(msg));
            _viewModel.AttachEmbedder(_embedder);
        }
        catch (Exception ex)
        {
            _viewModel.Log.Warn("Could not create the window embedder: " + ex.Message);
        }

        ShowPage(_viewModel.SelectedPageKey);
    }

    private void OnPageChanged(string key)
    {
        ShowPage(key);
    }

    /// <summary>Switches the visible page. The OriginalBot page owns the only visible host for the embedded bot window.</summary>
    private void ShowPage(string key)
    {
        DashboardPage.Visibility = key == "dashboard" ? Visibility.Visible : Visibility.Collapsed;
        GeneralPage.Visibility = key == "general" ? Visibility.Visible : Visibility.Collapsed;
        SkillsPage.Visibility = key == "skills" ? Visibility.Visible : Visibility.Collapsed;
        ProtectionPage.Visibility = key == "protection" ? Visibility.Visible : Visibility.Collapsed;
        LogsPage.Visibility = key == "logs" ? Visibility.Visible : Visibility.Collapsed;
        CoveragePage.Visibility = key == "coverage" ? Visibility.Visible : Visibility.Collapsed;
        OriginalBotPage.Visibility = key == "original-bot" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = key == "settings" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnExitRequested()
    {
        _ = CloseForExitAsync();
    }

    private async System.Threading.Tasks.Task CloseForExitAsync()
    {
        if (_allowClose)
            return;
        try
        {
            if (_viewModel != null)
                await _viewModel.ShutdownAsync();
        }
        catch
        {
            // Shutdown must not block closing.
        }
        _allowClose = true;
        Close();
    }

    private async void OnClosing(object sender, CancelEventArgs e)
    {
        if (_allowClose || _viewModel == null)
            return;

        e.Cancel = true;
        if (_shutdownStarted)
            return;
        _shutdownStarted = true;

        try
        {
            _viewModel?.Log.Info("Close requested; stopping any running OasisBot process before exit.");
            await _viewModel.ShutdownAsync();
        }
        catch
        {
            // Never leave the Manager hanging on shutdown.
        }
        finally
        {
            _allowClose = true;
            Close();
        }
    }

    private void OnClosed(object sender, EventArgs e)
    {
        try { _embedder?.Dispose(); } catch { /* ignore */ }
    }
}
