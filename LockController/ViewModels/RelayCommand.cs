using System.Windows.Input;

namespace LockController.ViewModels;

public sealed class RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    private readonly Action<object?> execute = execute ?? throw new ArgumentNullException(nameof(execute));

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        execute(parameter);
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class AsyncRelayCommand(
    Func<object?, Task> execute,
    Func<object?, bool>? canExecute = null,
    Action<Exception>? onError = null,
    bool allowConcurrentExecution = false) : ICommand
{
    private readonly Func<object?, Task> execute = execute ?? throw new ArgumentNullException(nameof(execute));
    private int executing;

    public event EventHandler? CanExecuteChanged;

    public bool IsExecuting => Volatile.Read(ref executing) != 0;

    public bool CanExecute(object? parameter) =>
        (allowConcurrentExecution || !IsExecuting) && (canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        await ExecuteAsync(parameter);
    }

    public async Task ExecuteAsync(object? parameter = null)
    {
        if (!CanExecute(parameter)) return;
        if (!allowConcurrentExecution && Interlocked.Exchange(ref executing, 1) != 0) return;

        RaiseCanExecuteChanged();
        try
        {
            await execute(parameter);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown or profile switch.
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
        }
        finally
        {
            if (!allowConcurrentExecution)
                Interlocked.Exchange(ref executing, 0);
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
