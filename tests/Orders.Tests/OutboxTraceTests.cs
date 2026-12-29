using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Orders.Core;

namespace Orders.Tests;

/// <summary>docs/connected-traces.md#1-the-outbox</summary>
[Collection(Containers.Name)]
public sealed class OutboxTraceTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Broken_without_a_stored_traceparent_the_dispatch_starts_a_new_trace()
    {
        var (request, dispatch) = await PlaceAndDispatchAsync(forgetTraceContext: true);

        Assert.NotEqual(request.TraceId, dispatch.TraceId);
        Assert.Equal(default, dispatch.ParentSpanId);
    }

    [Fact]
    public async Task Fixed_by_storing_the_traceparent_with_the_event()
    {
        var (request, dispatch) = await PlaceAndDispatchAsync(forgetTraceContext: false);

        Assert.Equal(request.TraceId, dispatch.TraceId);
        Assert.Equal(request.SpanId, dispatch.ParentSpanId);
        Assert.Equal("vendor=abc", dispatch.TraceStateString);
    }

    [Fact]
    public async Task Still_lost_baggage_is_not_part_of_the_traceparent()
    {
        var (request, dispatch) = await PlaceAndDispatchAsync(forgetTraceContext: false);

        Assert.Equal("gold", request.GetBaggageItem("customer.tier"));
        Assert.Null(dispatch.GetBaggageItem("customer.tier"));
    }

    private async Task<(Activity Request, Activity Dispatch)> PlaceAndDispatchAsync(bool forgetTraceContext)
    {
        await using var db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        var store = new OrderStore(db);
        await store.EnsureSchemaAsync();

        var spans = new Captured<Activity>();
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(OrderTelemetry.Name)
            .AddInMemoryExporter(spans)
            .Build();

        using (var request = OrderTelemetry.Source.StartActivity("request", ActivityKind.Server)!)
        {
            request.TraceStateString = "vendor=abc";
            request.SetBaggage("customer.tier", "gold");
            await store.PlaceAsync("KEYBOARD", 1);
        }

        if (forgetTraceContext)
        {
            // What an outbox table without these columns has to work with.
            await using var forget = db.CreateCommand("UPDATE outbox SET traceparent = NULL, tracestate = NULL");
            await forget.ExecuteNonQueryAsync();
        }

        var dispatcher = new OutboxDispatcher(db, new NoBroker(), NullLogger<OutboxDispatcher>.Instance);
        Assert.Equal(1, await dispatcher.DispatchAsync());

        var finished = spans.Snapshot();
        return (finished.Single(x => x.DisplayName == "request"),
            finished.Single(x => x.DisplayName == "dispatch outbox message"));
    }
}

internal sealed class NoBroker : IOrderPublisher
{
    public Task PublishAsync(Guid messageId, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
