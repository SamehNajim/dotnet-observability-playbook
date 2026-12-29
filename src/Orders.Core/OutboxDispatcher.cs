using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;

namespace Orders.Core;

public interface IOrderPublisher
{
    Task PublishAsync(Guid messageId, ReadOnlyMemory<byte> body, CancellationToken cancellationToken);
}

public sealed class OutboxDispatcher(NpgsqlDataSource db, IOrderPublisher publisher, ILogger<OutboxDispatcher> logger)
{
    /// <summary>Publishes up to 20 waiting events and returns how many were sent.</summary>
    public async Task<int> DispatchAsync(CancellationToken cancellationToken = default)
    {
        // Polling runs all day and mostly finds nothing, so its queries are not traced.
        using var quiet = SuppressInstrumentationScope.Begin();
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var sent = new List<long>();
        foreach (var message in await ReadBatchAsync(connection, transaction, cancellationToken))
        {
            if (!await TryPublishAsync(message, cancellationToken))
            {
                break; // Keep the order of events: this one goes first in the next round.
            }

            sent.Add(message.Id);
        }

        await using var update = new NpgsqlCommand(
            "UPDATE outbox SET sent_at = now() WHERE id = ANY(@ids)", connection, transaction);
        update.Parameters.AddWithValue("ids", sent);
        await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return sent.Count;
    }

    private async Task<bool> TryPublishAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        using var traced = SuppressInstrumentationScope.Begin(false);

        // This runs in another process, later. The stored context is the only link to the request.
        ActivityContext.TryParse(message.TraceParent, message.TraceState, isRemote: true, out var parent);
        using var activity = OrderTelemetry.Source.StartActivity("dispatch outbox message", ActivityKind.Internal, parent);
        try
        {
            await publisher.PublishAsync(message.MessageId, Encoding.UTF8.GetBytes(message.Payload), cancellationToken);
            OrderTelemetry.RecordOutboxDelay(message.Waited);
            logger.LogInformation("Published order {OrderId}", message.MessageId);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            activity.RecordFailure(exception);
            logger.LogError(exception, "Publishing order {OrderId} failed", message.MessageId);
            return false;
        }
    }

    private static async Task<List<OutboxMessage>> ReadBatchAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var select = new NpgsqlCommand("""
            SELECT id, message_id, payload::text, traceparent, tracestate, clock_timestamp() - created_at
            FROM outbox WHERE sent_at IS NULL ORDER BY id LIMIT 20 FOR UPDATE SKIP LOCKED
            """, connection, transaction);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        var batch = new List<OutboxMessage>();
        while (await reader.ReadAsync(cancellationToken))
        {
            batch.Add(new OutboxMessage(
                reader.GetInt64(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetTimeSpan(5)));
        }

        return batch;
    }

    private sealed record OutboxMessage(
        long Id, Guid MessageId, string Payload, string? TraceParent, string? TraceState, TimeSpan Waited);
}
