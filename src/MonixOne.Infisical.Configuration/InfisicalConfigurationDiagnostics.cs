using System.Text.Json;
using Microsoft.Extensions.Options;

namespace MonixOne.Infisical.Configuration;

internal static class InfisicalConfigurationDiagnostics
{
    internal static InfisicalConfigurationDiagnosticException InvalidSecret(
        string? key,
        string? value,
        string reason
    ) =>
        new(
            "ValidateResponse",
            [new(reason, ConfigurationKey: key, IncomingValueMasked: Mask(value))]
        );

    internal static InfisicalConfigurationDiagnosticException ReloadFailed(
        Exception exception,
        IReadOnlyDictionary<string, string> incoming
    )
    {
        IEnumerable<Exception> failures = exception is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions
            : [exception];
        var issues = new List<InfisicalConfigurationIssue>();
        foreach (var failure in failures)
        {
            if (failure is OptionsValidationException validation)
            {
                var optionsType = validation.OptionsType.FullName;
                var reportedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var unkeyedFailures = 0;
                foreach (var message in validation.Failures)
                {
                    var key = ReadValidatorKey(message);
                    if (key is null)
                    {
                        unkeyedFailures++;
                    }
                    else if (reportedKeys.Add(key))
                    {
                        incoming.TryGetValue(key, out var value);
                        issues.Add(
                            new("OptionsValidationException.", optionsType, key, Mask(value))
                        );
                    }
                }

                if (unkeyedFailures > 0 || reportedKeys.Count == 0)
                {
                    issues.Add(
                        new(
                            $"OptionsValidationException. Validation failures without a configuration key: {unkeyedFailures}.",
                            optionsType
                        )
                    );
                }
            }
            else if (ReadBindingKey(failure) is { } key && incoming.TryGetValue(key, out var value))
            {
                issues.Add(
                    new(
                        "Configuration binding failed.",
                        ConfigurationKey: key,
                        IncomingValueMasked: Mask(value)
                    )
                );
            }
            else
            {
                issues.Add(new($"{failure.GetType().FullName} in a reload subscriber."));
            }
        }

        // Binder and validator exceptions may contain credentials, including in inner exceptions.
        return new("OnReload", issues, "Configuration was published.");
    }

    private static string? ReadValidatorKey(string? message)
    {
        const string prefix = "Configuration key '";
        if (message is null || !message.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var end = message.IndexOf("': ", prefix.Length, StringComparison.Ordinal);
        return end > prefix.Length ? message[prefix.Length..end] : null;
    }

    private static string? ReadBindingKey(Exception exception)
    {
        const string prefix = "Failed to convert configuration value ";
        const string pathStart = "' at '";
        const string pathEnd = "' to type '";
        if (
            exception is not InvalidOperationException
            || !exception.Message.StartsWith(prefix, StringComparison.Ordinal)
        )
        {
            return null;
        }

        var end = exception.Message.LastIndexOf(pathEnd, StringComparison.Ordinal);
        var start =
            end > prefix.Length
                ? exception.Message.LastIndexOf(pathStart, end, StringComparison.Ordinal)
                : -1;
        return start >= prefix.Length && start + pathStart.Length < end
            ? exception.Message[(start + pathStart.Length)..end]
            : null;
    }

    private static string Mask(string? value)
    {
        const int maskLimit = 8;
        return value switch
        {
            null => "<missing>",
            "" => "<empty>",
            _ => new string('*', Math.Min(maskLimit, value.Length))
                + (value.Length > maskLimit ? "…" : "")
                + $" (length={value.Length})",
        };
    }
}

internal sealed record InfisicalConfigurationIssue(
    string Reason,
    string? OptionsType = null,
    string? ConfigurationKey = null,
    string? IncomingValueMasked = null
)
{
    internal string Describe()
    {
        var options = OptionsType is null ? "" : $" Options type: {OptionsType}.";
        var value = IncomingValueMasked is null
            ? ""
            : $" Configuration key {JsonSerializer.Serialize(ConfigurationKey)}. Incoming value: {IncomingValueMasked}.";
        return Reason + options + value;
    }
}

internal sealed class InfisicalConfigurationDiagnosticException(
    string stage,
    IReadOnlyList<InfisicalConfigurationIssue> issues,
    string? summary = null
)
    : InvalidOperationException(
        string.Join(
            ' ',
            issues
                .Select(issue => issue.Describe())
                .Prepend(summary)
                .Where(description => description is not null)
        )
    )
{
    internal string Stage { get; } = stage;
    internal IReadOnlyList<InfisicalConfigurationIssue> Issues { get; } = issues;
}
