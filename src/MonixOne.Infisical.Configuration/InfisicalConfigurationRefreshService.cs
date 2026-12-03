using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MonixOne.Infisical.Configuration;

internal sealed class InfisicalConfigurationRefreshService(
    InfisicalConfigurationProvider provider,
    InfisicalConfigurationOptions options,
    ILoggerFactory loggerFactory
) : BackgroundService
{
    private static readonly EventId _diagnosticEvent = new(1, "infisical.configuration.diagnostic");
    private readonly ILogger _logger =
        loggerFactory.CreateLogger<InfisicalConfigurationRefreshService>();
    private readonly ILogger _diagnosticLogger = loggerFactory.CreateLogger(
        "MonixOne.Infisical.Configuration.Diagnostics"
    );

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.RefreshInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await provider.RefreshAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (InfisicalConfigurationDiagnosticException exception)
                {
                    _logger.LogError(
                        exception,
                        "Failed to refresh configuration from Infisical during {InfisicalStage} for {InfisicalEnvironment} at {InfisicalSecretPath}.",
                        exception.Stage,
                        options.EnvironmentSlug,
                        options.SecretPath
                    );

                    foreach (var issue in exception.Issues)
                    {
                        LogDiagnostic(exception.Stage, issue);
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Failed to refresh configuration from Infisical.");
                    var reason = exception switch
                    {
                        HttpRequestException { StatusCode: { } status } =>
                            $"Infisical returned HTTP {(int)status} ({status}).",
                        TimeoutException => "Infisical refresh timed out.",
                        _ =>
                            $"{exception.GetType().Name} while refreshing Infisical configuration.",
                    };
                    LogDiagnostic("Refresh", new(reason));
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
    }

    private void LogDiagnostic(string stage, InfisicalConfigurationIssue issue)
    {
        var attributes = new List<KeyValuePair<string, object?>>
        {
            new("infisical_stage", stage),
            new("infisical_environment", options.EnvironmentSlug),
            new("infisical_secret_path", options.SecretPath),
            new("infisical_failure", issue.Reason),
        };
        if (issue.OptionsType is not null)
        {
            attributes.Add(new("options_type", issue.OptionsType));
        }

        if (issue.IncomingValueMasked is not null)
        {
            attributes.Add(new("configuration_key", issue.ConfigurationKey));
            attributes.Add(new("incoming_value_masked", issue.IncomingValueMasked));
        }

        _diagnosticLogger.Log(
            LogLevel.Error,
            _diagnosticEvent,
            attributes,
            exception: null,
            (_, _) =>
                $"Infisical {stage} failed in {options.EnvironmentSlug} at {options.SecretPath}. {issue.Describe()}"
        );
    }
}
