using System.Diagnostics;
using System.Text.Json;
using Npgsql;
using OpenTelemetry;

namespace Orders.Core;

public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity);

public sealed class OrderStore(NpgsqlDataSource db)
{
    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        using var quiet = SuppressInstrumentationScope.Begin();

        // The three processes start together. The lock stops them from creating the same table at once.
        await using var command = db.CreateCommand("""
            SELECT pg_advisory_xact_lock(1);
            CREATE TABLE IF NOT EXISTS orders (
                id uuid PRIMARY KEY, sku text NOT NULL, quantity int NOT NULL);
            CREATE TABLE IF NOT EXISTS outbox (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                message_id uuid NOT NULL,
                payload jsonb NOT NULL,
                traceparent text,
                tracestate text,
                created_at timestamptz NOT NULL DEFAULT now(),
                sent_at timestamptz);
            CREATE TABLE IF NOT EXISTS handled_orders (order_id uuid PRIMARY KEY);
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Saves the order and its event in one transaction, with the trace context the event belongs to.</summary>
    public async Task<Guid> PlaceAsync(string sku, int quantity, CancellationToken cancellationToken = default)
    {
        var order = new OrderPlaced(Guid.NewGuid(), sku, quantity);
        var trace = Activity.Current;

        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO orders (id, sku, quantity) VALUES (@id, @sku, @quantity);
            INSERT INTO outbox (message_id, payload, traceparent, tracestate)
            VALUES (@id, @payload::jsonb, @traceparent, @tracestate);
            """, connection, transaction);
        command.Parameters.AddWithValue("id", order.OrderId);
        command.Parameters.AddWithValue("sku", sku);
        command.Parameters.AddWithValue("quantity", quantity);
        command.Parameters.AddWithValue("payload", JsonSerializer.Serialize(order));
        command.Parameters.AddWithValue("traceparent", (object?)trace?.Id ?? DBNull.Value);
        command.Parameters.AddWithValue("tracestate", (object?)trace?.TraceStateString ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return order.OrderId;
    }

    /// <summary>Returns false when the order was already handled, because delivery is at least once.</summary>
    public async Task<bool> TryMarkHandledAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        await using var command = db.CreateCommand(
            "INSERT INTO handled_orders (order_id) VALUES (@id) ON CONFLICT DO NOTHING");
        command.Parameters.AddWithValue("id", orderId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
