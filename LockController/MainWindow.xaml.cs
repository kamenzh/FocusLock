using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using LockController.Services;
using LockController.ViewModels;

namespace LockController;

public partial class MainWindow : Window
{
    private readonly WpfThemeService themeService = new();
    private MainViewModel? viewModel;
    private TrayIconService? trayIcon;
    private bool allowExit;
    private bool isSessionEnding;
    private bool isShuttingDown;
    private bool shutdownCompleted;

    public MainWindow()
    {
        InitializeComponent();
        if (Application.Current is not null)
            Application.Current.SessionEnding += Current_SessionEnding;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ControllerSettings settings;
            try
            {
                settings = await ControllerSettings.LoadAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                if (isShuttingDown || shutdownCompleted) return;
                settings = new ControllerSettings();
                InitializeDashboard(settings);
                viewModel?.ReportConfigurationError(ex.Message);
                return;
            }

            if (isShuttingDown || shutdownCompleted) return;
            InitializeDashboard(settings);
            viewModel?.Start();
        }
        catch (Exception ex)
        {
            if (isShuttingDown || shutdownCompleted) return;
            MessageBox.Show(this, $"Unable to initialize FocusLock Dashboard:\n\n{ex.Message}", "FocusLock Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void InitializeDashboard(ControllerSettings settings)
    {
        var dialogService = new WpfDialogService(() => IsVisible ? this : null);
        var clientFactory = new FocusLockClientFactory();

        viewModel = new MainViewModel(
            settings,
            clientFactory,
            dialogService,
            themeService,
            TimeProvider.System,
            DispatchToUi);

        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        DataContext = viewModel;

        trayIcon = new TrayIconService(
            onOpenRequested: () => DispatchToUi(RestoreFromTray),
            onExitRequested: () => DispatchToUi(ExitFromTray));
        trayIcon.UpdateTooltip(viewModel.TrayTooltipText);
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.TrayTooltipText) && viewModel is not null)
            trayIcon?.UpdateTooltip(viewModel.TrayTooltipText);
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitFromTray()
    {
        allowExit = true;
        Close();
    }

    private void Current_SessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        allowExit = true;
        isSessionEnding = true;
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!allowExit && viewModel is { MinimizeToTrayOnClose: true })
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (shutdownCompleted) return;

        if (isSessionEnding)
        {
            isShuttingDown = true;
            shutdownCompleted = true;

            if (viewModel is not null)
            {
                viewModel.PropertyChanged -= ViewModel_PropertyChanged;
                viewModel.Dispose();
                viewModel = null;
            }

            trayIcon?.Dispose();
            trayIcon = null;
            return;
        }

        if (isShuttingDown)
        {
            e.Cancel = true;
            return;
        }
        isShuttingDown = true;

        if (viewModel is not null)
            viewModel.PropertyChanged -= ViewModel_PropertyChanged;

        trayIcon?.Dispose();
        trayIcon = null;

        if (viewModel is not null)
        {
            e.Cancel = true;
            try
            {
                await viewModel.ShutdownAsync();
            }
            catch
            {
                // Shutdown must never crash the application.
            }
            finally
            {
                viewModel = null;
                allowExit = true;
                shutdownCompleted = true;
                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                    _ = Dispatcher.BeginInvoke(Close);
            }
        }
        else
        {
            shutdownCompleted = true;
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        if (Application.Current is not null)
            Application.Current.SessionEnding -= Current_SessionEnding;

        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            viewModel.Dispose();
            viewModel = null;
        }

        trayIcon?.Dispose();
        trayIcon = null;
    }

    private void DispatchToUi(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (Dispatcher.CheckAccess())
            action();
        else
            Dispatcher.BeginInvoke(action);
    }
}
