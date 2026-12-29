using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using Orders.Core;

namespace Orders.Tests;

/// <summary>docs/signals-that-answer.md#5-logs-you-cannot-join-to-a-trace</summary>
public sealed class LogCorrelationTests
{
    [Fact]
    public void Broken_the_json_console_leaves_out_the_trace_id_by_default()
    {
        var (output, traceId) = LogToConsole(logging => logging.AddJsonConsole());

        Assert.Contains("Accepted order", output);
        Assert.DoesNotContain(traceId, output);
    }

    [Fact]
    public void Fixed_by_including_scopes()
    {
        var (output, traceId) = LogToConsole(logging => logging.AddJsonConsole(options => options.IncludeScopes = true));

        Assert.Contains("Accepted order", output);
        Assert.Contains(traceId, output);
    }

    [Fact]
    public void Broken_an_interpolated_message_has_no_order_id_to_filter_on()
    {
        var (record, _) = Export(logger => logger.LogInformation($"Accepted order {42}"));

        Assert.DoesNotContain(record.Attributes ?? [], x => x.Key == "OrderId");
    }

    [Fact]
    public void Fixed_by_a_message_template_and_the_trace_id_comes_with_the_record()
    {
        var (record, traceId) = Export(logger => logger.LogInformation("Accepted order {OrderId}", 42));

        Assert.Contains(record.Attributes!, x => x is { Key: "OrderId", Value: 42 });
        Assert.Equal(traceId, record.TraceId);
    }

    private static (string Output, string TraceId) LogToConsole(Action<ILoggingBuilder> configure)
    {
        var original = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            using var tracing = Sdk.CreateTracerProviderBuilder().AddSource(OrderTelemetry.Name).Build();
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            configure(builder.Logging);
            string traceId;
            using (var host = builder.Build()) // Disposing the host flushes the console queue.
            using (var activity = OrderTelemetry.Source.StartActivity("request")!)
            {
                host.Services.GetRequiredService<ILogger<LogCorrelationTests>>().LogInformation("Accepted order {OrderId}", 42);
                traceId = activity.TraceId.ToString();
            }

            return (output.ToString(), traceId);
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    private static (LogRecord Record, ActivityTraceId TraceId) Export(Action<ILogger> log)
    {
        var records = new List<LogRecord>();
        using var tracing = Sdk.CreateTracerProviderBuilder().AddSource(OrderTelemetry.Name).Build();
        using var loggers = LoggerFactory.Create(logging =>
            logging.AddOpenTelemetry(options => options.AddInMemoryExporter(records)));
        using var activity = OrderTelemetry.Source.StartActivity("request")!;
        log(loggers.CreateLogger("Orders"));
        return (records.Single(), activity.TraceId);
    }
}
