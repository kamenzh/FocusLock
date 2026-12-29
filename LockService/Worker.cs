namespace LockService;

public sealed class Worker(LockManager manager, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await manager.ReconcileAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "Unable to persist lock or policy state; will retry");
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Unexpected error during policy reconciliation; worker will continue running");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            try
            {
                await manager.FlushAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Unable to flush pending policy usage state during shutdown");
            }
        }
    }
}
