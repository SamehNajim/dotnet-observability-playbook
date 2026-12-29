using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orders.Core;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Orders.Consumer;

public sealed class OrderConsumer(
    OrderStore store, IConfiguration configuration, ILogger<OrderConsumer> logger) : BackgroundService
{
    /// <summary>A made-up product that always fails, so that you can look at a failed trace.</summary>
    public const string FailingSku = "ALWAYS-FAILS";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await store.EnsureSchemaAsync(stoppingToken);
        var uri = new Uri(configuration["RabbitMq:Uri"] ?? throw new InvalidOperationException("RabbitMq:Uri is not set."));
        await using var connection = await new ConnectionFactory { Uri = uri }.CreateConnectionAsync(stoppingToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
        await OrderQueue.DeclareAsync(channel, stoppingToken);
        await channel.BasicQosAsync(0, prefetchCount: 10, global: false, stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            if (await TryHandleAsync(delivery.Body, stoppingToken))
            {
                await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, stoppingToken);
            }
            else
            {
                await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, stoppingToken);
            }
        };
        await channel.BasicConsumeAsync(OrderQueue.Name, autoAck: false, consumer, stoppingToken);
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private async Task<bool> TryHandleAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        // The RabbitMQ client already started a "deliver" span from the message headers. This is its child.
        using var activity = OrderTelemetry.Source.StartActivity("handle order", ActivityKind.Internal);
        try
        {
            var order = JsonSerializer.Deserialize<OrderPlaced>(body.Span)
                ?? throw new InvalidOperationException("The message body is empty.");
            activity?.SetTag("order.id", order.OrderId); // Fine on a span. Not on a metric.
            if (order.Sku == FailingSku)
            {
                throw new InvalidOperationException($"No stock record for {order.Sku}.");
            }

            var first = await store.TryMarkHandledAsync(order.OrderId, cancellationToken);
            logger.LogInformation("Handled order {OrderId}, first delivery: {First}", order.OrderId, first);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            activity.RecordFailure(exception);
            logger.LogError(exception, "Handling an order failed; it goes to {Queue}", OrderQueue.DeadLetters);
            return false;
        }
    }
}
