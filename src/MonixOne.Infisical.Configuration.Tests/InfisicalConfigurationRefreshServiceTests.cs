using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace MonixOne.Infisical.Configuration.Tests;

public sealed class InfisicalConfigurationRefreshServiceTests
{
    [Theory]
    [InlineData("sample-token-123", "********… (length=16)")]
    [InlineData("abc", "*** (length=3)")]
    [InlineData("", "<empty>")]
    [InlineData(null, "<missing>")]
    public async Task BackgroundRefresh_LogsOptionsFailureWithOnlyMaskedIncomingValue(
        string? value,
        string expectedPreview
    )
    {
        const string secretInValidatorMessage = "credential-from-validator";
        const string unrelatedValue = "unrelated-credential";
        var cancellation = TestContext.Current.CancellationToken;
        var handler = new FakeInfisicalHandler();
        var options = FakeInfisicalHandler.Options();
        options.EnvironmentSlug = "staging";
        options.SecretPath = "/identity";
        options.RefreshInterval = TimeSpan.FromMilliseconds(25);
        using var provider = new InfisicalConfigurationProvider(options, handler);
        using var configuration = new ConfigurationRoot([provider]);
        var services = new ServiceCollection();
        services
            .AddOptions<ApplicationOptions>()
            .Bind(configuration.GetSection("Application"))
            .Validate(
                settings => settings.Value == "initial",
                $"Configuration key 'Application:Value': Invalid credential {secretInValidatorMessage}."
            )
            .Validate(settings => settings.Value == "initial", secretInValidatorMessage);
        using var serviceProvider = services.BuildServiceProvider();
        var monitor = serviceProvider.GetRequiredService<IOptionsMonitor<ApplicationOptions>>();
        monitor.CurrentValue.Value.ShouldBe("initial");
        handler.Secrets = value is null
            ? [("Application__Unrelated", unrelatedValue)]
            : [("Application__Value", value), ("Application__Unrelated", unrelatedValue)];
        var logger = new RefreshLogger();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logger));
        using var service = new InfisicalConfigurationRefreshService(
            provider,
            options,
            loggerFactory
        );

        await service.StartAsync(cancellation);
        var failure = await logger.Error.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellation);
        var diagnostic = await logger.Diagnostic.Task.WaitAsync(
            TimeSpan.FromSeconds(3),
            cancellation
        );
        await service.StopAsync(cancellation);

        diagnostic.Category.ShouldBe("MonixOne.Infisical.Configuration.Diagnostics");
        diagnostic.EventId.Name.ShouldBe("infisical.configuration.diagnostic");
        diagnostic.Message.ShouldContain("OnReload failed in staging at /identity.");
        diagnostic.Message.ShouldContain("OptionsValidationException");
        diagnostic.Message.ShouldContain(nameof(ApplicationOptions));
        diagnostic.Message.ShouldContain(
            $"Configuration key \"Application:Value\". Incoming value: {expectedPreview}."
        );
        diagnostic.Attributes["infisical_stage"].ShouldBe("OnReload");
        diagnostic.Attributes["infisical_environment"].ShouldBe("staging");
        diagnostic.Attributes["infisical_secret_path"].ShouldBe("/identity");
        diagnostic.Attributes["options_type"].ShouldBe(typeof(ApplicationOptions).FullName);
        diagnostic.Attributes["configuration_key"].ShouldBe("Application:Value");
        diagnostic.Attributes["incoming_value_masked"].ShouldBe(expectedPreview);
        logger.Diagnostics.ShouldContain(entry =>
            !entry.Attributes.ContainsKey("configuration_key")
            && entry.Message.Contains("Validation failures without a configuration key: 1.")
        );
        var logged =
            string.Join(
                ' ',
                logger.Diagnostics.Select(entry =>
                    entry.Message + string.Join(' ', entry.Attributes.Values)
                )
            ) + failure;
        logged.ShouldNotContain(secretInValidatorMessage);
        logged.ShouldNotContain(unrelatedValue);
        if (!string.IsNullOrEmpty(value))
        {
            logged.ShouldNotContain(value);
        }

        handler.Secrets = [("Application__Value", "initial")];
        await provider.RefreshAsync(cancellation);
        monitor.CurrentValue.Value.ShouldBe("initial");
    }

    [Fact]
    public async Task BackgroundRefresh_LogsEmptyResponseAndRecoversOnNextTick()
    {
        var handler = new FakeInfisicalHandler { Secrets = [] };
        var options = FakeInfisicalHandler.Options();
        options.RefreshInterval = TimeSpan.FromMilliseconds(25);
        using var provider = new InfisicalConfigurationProvider(options, handler);
        provider.Set("Application:Value", "preserved");
        var logger = new RefreshLogger();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logger));
        using var service = new InfisicalConfigurationRefreshService(
            provider,
            options,
            loggerFactory
        );

        await service.StartAsync(TestContext.Current.CancellationToken);
        var error = await logger.Error.Task.WaitAsync(
            TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken
        );
        error.Message.ShouldContain("no secrets");
        var diagnostic = await logger.Diagnostic.Task.WaitAsync(
            TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken
        );
        diagnostic.Attributes["infisical_stage"].ShouldBe("ValidateResponse");
        diagnostic.Message.ShouldContain("no secrets");
        provider.TryGet("Application:Value", out var retained).ShouldBeTrue();
        retained.ShouldBe("preserved");
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = provider
            .GetReloadToken()
            .RegisterChangeCallback(_ => changed.TrySetResult(), null);
        handler.Secrets = [("Application__Value", "recovered")];

        await changed.Task.WaitAsync(
            TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken
        );
        await service.StopAsync(TestContext.Current.CancellationToken);

        provider.TryGet("Application:Value", out var updated).ShouldBeTrue();
        updated.ShouldBe("recovered");
        handler.ListCount.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task StopAsync_AbortsActiveHttpRequestWithoutLoggingShutdownAsError()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeInfisicalHandler
        {
            List = async (_, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return FakeInfisicalHandler.SecretsResponse();
            },
        };
        var options = FakeInfisicalHandler.Options();
        options.RefreshInterval = TimeSpan.FromMilliseconds(25);
        using var provider = new InfisicalConfigurationProvider(options, handler);
        var logger = new RefreshLogger();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logger));
        using var service = new InfisicalConfigurationRefreshService(
            provider,
            options,
            loggerFactory
        );
        await service.StartAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(
            TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken
        );

        await service
            .StopAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        service.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
        logger.Error.Task.IsCompleted.ShouldBeFalse();
        logger.Diagnostics.ShouldBeEmpty();
        handler.ListCount.ShouldBe(1);
    }

    private sealed class RefreshLogger : ILoggerProvider
    {
        public TaskCompletionSource<Exception> Error { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<DiagnosticEntry> Diagnostic { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<DiagnosticEntry> Diagnostics { get; } = new();

        public ILogger CreateLogger(string categoryName) => new LogCollector(this, categoryName);

        public void Dispose() { }

        private sealed class LogCollector(RefreshLogger owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                if (logLevel != LogLevel.Error)
                    return;

                if (exception is not null)
                {
                    owner.Error.TrySetResult(exception);
                }
                else if (state is IEnumerable<KeyValuePair<string, object?>> attributes)
                {
                    var entry = new DiagnosticEntry(
                        category,
                        eventId,
                        formatter(state, null),
                        attributes.ToDictionary()
                    );
                    owner.Diagnostics.Enqueue(entry);
                    owner.Diagnostic.TrySetResult(entry);
                }
            }
        }
    }

    private sealed record DiagnosticEntry(
        string Category,
        EventId EventId,
        string Message,
        IReadOnlyDictionary<string, object?> Attributes
    );

    public sealed class ApplicationOptions
    {
        public string? Value { get; set; }
    }
}
