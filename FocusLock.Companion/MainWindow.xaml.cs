using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FocusLock.Companion.Services;
using FocusLock.Companion.ViewModels;

namespace FocusLock.Companion;

public partial class MainWindow : Window
{
    private readonly WpfThemeService themeService = new();
    private readonly bool startMinimized;

    private CompanionViewModel? viewModel;
    private TrayService? trayService;
    private bool allowExit;
    private bool isSessionEnding;
    private bool isShuttingDown;
    private bool shutdownCompleted;
    private bool initialized;

    public MainWindow() : this(startMinimized: false)
    {
    }

    public MainWindow(bool startMinimized)
    {
        this.startMinimized = startMinimized;
        InitializeComponent();

        if (startMinimized)
            ShowInTaskbar = false;

        if (Application.Current is not null)
            Application.Current.SessionEnding += Current_SessionEnding;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeAsync();
    }

    public async Task InitializeAsync()
    {
        if (initialized || isShuttingDown || shutdownCompleted)
            return;
        initialized = true;

        try
        {
            CompanionSettings settings;
            try
            {
                settings = await CompanionSettings.LoadAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                if (isShuttingDown || shutdownCompleted) return;
                settings = new CompanionSettings();
                InitializeCompanion(settings);
                viewModel?.ReportConfigurationError(ex.Message);
                if (startMinimized && !settings.MinimizeToTrayOnClose)
                {
                    ShowInTaskbar = true;
                    WindowState = WindowState.Minimized;
                    Show();
                }
                return;
            }

            if (isShuttingDown || shutdownCompleted) return;

            InitializeCompanion(settings);
            viewModel?.Start();

            if (startMinimized && !settings.MinimizeToTrayOnClose)
            {
                ShowInTaskbar = true;
                WindowState = WindowState.Minimized;
                Show();
            }
        }
        catch (Exception ex)
        {
            if (isShuttingDown || shutdownCompleted) return;
            if (IsVisible)
            {
                MessageBox.Show(
                    this,
                    $"Unable to start FocusLock Companion:\n\n{ex.Message}",
                    "FocusLock Companion Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            else
            {
                MessageBox.Show(
                    $"Unable to start FocusLock Companion:\n\n{ex.Message}",
                    "FocusLock Companion Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
    }

    private void InitializeCompanion(CompanionSettings settings)
    {
        trayService = new TrayService(
            onOpenRequested: () => DispatchToUi(RestoreFromTray),
            onExitRequested: () => DispatchToUi(ExitFromTray));

        var dialogService = new WpfDialogService(() => IsVisible ? this : null);
        var apiClient = new CompanionApiClient(settings);

        viewModel = new CompanionViewModel(
            settings,
            apiClient,
            dialogService,
            themeService,
            trayService,
            TimeProvider.System,
            DispatchToUi);

        viewModel.BringToFrontRequested += ViewModel_BringToFrontRequested;
        DataContext = viewModel;
        trayService.UpdateTooltip(viewModel.TrayTooltipText);
    }

    private void ViewModel_BringToFrontRequested(object? sender, EventArgs e) =>
        DispatchToUi(BringToFrontUrgent);

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void BringToFrontUrgent()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        var previousTopmost = Topmost;
        Topmost = true;
        Activate();
        Topmost = previousTopmost;
    }

    private void ChartScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            return;

        if (sender is not DependencyObject source)
            return;

        var parent = FindParentScrollViewer(source);
        if (parent is null)
            return;

        e.Handled = true;
        var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        };
        parent.RaiseEvent(forwarded);
    }

    private static ScrollViewer? FindParentScrollViewer(DependencyObject child)
    {
        var current = VisualTreeHelper.GetParent(child);
        while (current is not null)
        {
            if (current is ScrollViewer scrollViewer)
                return scrollViewer;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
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
                viewModel.BringToFrontRequested -= ViewModel_BringToFrontRequested;
                viewModel.Dispose();
                viewModel = null;
            }

            trayService?.Dispose();
            trayService = null;
            return;
        }

        if (isShuttingDown)
        {
            e.Cancel = true;
            return;
        }
        isShuttingDown = true;

        if (viewModel is not null)
            viewModel.BringToFrontRequested -= ViewModel_BringToFrontRequested;

        trayService?.Dispose();
        trayService = null;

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
            viewModel.BringToFrontRequested -= ViewModel_BringToFrontRequested;
            viewModel.Dispose();
            viewModel = null;
        }

        trayService?.Dispose();
        trayService = null;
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
