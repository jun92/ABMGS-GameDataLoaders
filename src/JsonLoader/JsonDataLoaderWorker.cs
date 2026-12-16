using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JsonLoader;

public sealed partial class JsonDataLoaderWorker(
    JsonDataLoaderRunner runner,
    IHostApplicationLifetime appLifetime,
    ILogger<JsonDataLoaderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await runner.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogJsonDataLoaderWasCancelled();
        }
        catch (Exception ex)
        {
            LogAnUnhandledErrorOccurredWhileLoadingJsonData(ex);
            Environment.ExitCode = 1;
        }
        finally
        {
            appLifetime.StopApplication();
        }
    }

    [LoggerMessage(LogLevel.Warning, "JSON Data Loader was cancelled")]
    partial void LogJsonDataLoaderWasCancelled();

    [LoggerMessage(LogLevel.Critical, "An unhandled error occurred while loading JSON data")]
    partial void LogAnUnhandledErrorOccurredWhileLoadingJsonData(Exception exception);
}
