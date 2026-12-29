using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RabbitMQ.Client;

namespace Orders.Core;

/// <summary>What the three processes share: the database and the telemetry setup.</summary>
public static class OrdersHost
{
    public static IHostApplicationBuilder AddOrders(this IHostApplicationBuilder builder, string serviceName)
    {
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
            builder.Configuration.GetConnectionString("Orders")
            ?? throw new InvalidOperationException("ConnectionStrings:Orders is not set.")));

        // The host puts TraceId and SpanId in a log scope. The console prints scopes only when asked.
        builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);

        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing => tracing.AddSource(
                OrderTelemetry.Name,
                "Npgsql",
                // Without a listener on the publisher source, the client does not write a traceparent header.
                RabbitMQActivitySource.PublisherSourceName,
                RabbitMQActivitySource.SubscriberSourceName))
            .WithMetrics(metrics => metrics.AddMeter(OrderTelemetry.Name))
            .WithLogging(configureBuilder: null, options => options.IncludeFormattedMessage = true);

        if (!string.IsNullOrEmpty(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            telemetry.UseOtlpExporter();
        }

        return builder;
    }
}
