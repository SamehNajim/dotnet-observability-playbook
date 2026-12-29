using RabbitMQ.Client;

namespace Orders.Core;

public sealed class RabbitMqPublisher : IOrderPublisher, IAsyncDisposable
{
    private readonly IConnection _connection;
    private readonly IChannel _channel;

    private RabbitMqPublisher(IConnection connection, IChannel channel) => (_connection, _channel) = (connection, channel);

    public static async Task<RabbitMqPublisher> ConnectAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        var connection = await new ConnectionFactory { Uri = uri }.CreateConnectionAsync(cancellationToken);
        var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true), cancellationToken);
        await OrderQueue.DeclareAsync(channel, cancellationToken);
        return new RabbitMqPublisher(connection, channel);
    }

    public async Task PublishAsync(Guid messageId, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        // The client adds the traceparent header itself. See OrdersHost for the condition.
        var properties = new BasicProperties { MessageId = messageId.ToString(), Persistent = true };
        await _channel.BasicPublishAsync("", OrderQueue.Name, mandatory: true, properties, body, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _channel.DisposeAsync();
        await _connection.DisposeAsync();
    }
}

public static class OrderQueue
{
    public const string Name = "orders.placed";
    public const string DeadLetters = "orders.placed.dead";

    public static async Task DeclareAsync(IChannel channel, CancellationToken cancellationToken = default)
    {
        await channel.QueueDeclareAsync(DeadLetters, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: cancellationToken);
        await channel.QueueDeclareAsync(Name, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = DeadLetters,
            },
            cancellationToken: cancellationToken);
    }
}
