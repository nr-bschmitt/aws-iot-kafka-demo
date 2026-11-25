using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace IotDemo.Shared.Logging;

public static class LoggingSetup
{
    /// <summary>
    /// Console logging in the format Fluent Bit ships to New Relic, with the logs-in-context token.
    /// The minimum level comes from configuration, e.g. the <c>Logging__LogLevel__Default</c> env var.
    /// </summary>
    public static ILoggingBuilder AddIotDemoLogging(this ILoggingBuilder logging)
    {
        logging.ClearProviders();
        logging.AddConsole(o => o.FormatterName = NewRelicConsoleFormatter.FormatterName);
        logging.AddConsoleFormatter<NewRelicConsoleFormatter, ConsoleFormatterOptions>();
        return logging;
    }
}
