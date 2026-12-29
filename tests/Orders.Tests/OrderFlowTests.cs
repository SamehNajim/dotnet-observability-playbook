using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orders.Consumer;
using Orders.Core;
using Orders.Worker;
using RabbitMQ.Client;

namespace Orders.Tests;

/// <summary>The API, the outbox worker and the consumer together, on a real database and broker.</summary>
[Collection(Containers.Name)]
public sealed class OrderFlowTests(PostgresFixture postgres, RabbitMqFixture rabbit)
{
    [Fact]
    public async Task One_trace_covers_the_api_the_outbox_the_broker_and_the_consumer()
    {
        var trace = await PlaceOrderAsync("KEYBOARD");

        // Follow the parents back from the last span to the request.
        var path = new List<string>();
        for (var span = trace.Single(x => x.DisplayName == "handle order");
             span is not null;
             span = trace.SingleOrDefault(x => x.SpanId == span.ParentSpanId))
        {
            path.Add(span.Source.Name);
        }

        Assert.Equal(
            ["Orders", "RabbitMQ.Client.Subscriber", "RabbitMQ.Client.Publisher", "Orders", "Microsoft.AspNetCore"],
            path);
        Assert.DoesNotContain(trace, x => x.Status == ActivityStatusCode.Error);
    }

    [Fact]
    public async Task A_failed_order_is_an_error_in_the_trace_of_its_request_and_is_dead_lettered()
    {
        var trace = await PlaceOrderAsync(OrderConsumer.FailingSku);

        var failed = trace.Single(x => x.Status == ActivityStatusCode.Error);
        Assert.Equal("handle order", failed.DisplayName);

        await using var connection = await rabbit.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        await Wait.UntilAsync(async () => await channel.BasicGetAsync(OrderQueue.DeadLetters, autoAck: true) is not null);
    }

    /// <summary>Returns every span of the trace that the request started.</summary>
    private async Task<Activity[]> PlaceOrderAsync(string sku)
    {
        await using (var publisher = await RabbitMqPublisher.ConnectAsync(rabbit.Uri))
        await using (var connection = await rabbit.ConnectAsync())
        await using (var channel = await connection.CreateChannelAsync())
        {
            await channel.QueuePurgeAsync(OrderQueue.Name); // The broker is shared with other tests.
        }

        var database = await postgres.CreateDatabaseAsync();
        await using var api = new ApiFactory(database);
        using var client = api.CreateClient();
        using var worker = CreateHost<OutboxWorker>(database);
        using var consumer = CreateHost<OrderConsumer>(database);
        await worker.StartAsync();
        await consumer.StartAsync();

        var response = await client.PostAsJsonAsync("/orders", new { sku, quantity = 1, channel = "web" });
        response.EnsureSuccessStatusCode();
        var traceId = (await response.Content.ReadFromJsonAsync<Accepted>())!.TraceId;

        // The deliver span ends last, after the acknowledgement.
        await Wait.UntilAsync(() => Task.FromResult(api.Spans.Snapshot().Any(x =>
            x.TraceId.ToString() == traceId && x.Source.Name == RabbitMQActivitySource.SubscriberSourceName)));
        await worker.StopAsync();
        await consumer.StopAsync();
        return [.. api.Spans.Snapshot().Where(x => x.TraceId.ToString() == traceId)];
    }

    private IHost CreateHost<TWorker>(string database) where TWorker : class, IHostedService
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Orders"] = database,
            ["RabbitMq:Uri"] = rabbit.Uri.ToString(),
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "",
        });
        builder.AddOrders(typeof(TWorker).Name);
        builder.Services.AddSingleton<OrderStore>();
        builder.Services.AddHostedService<TWorker>();
        return builder.Build();
    }

    private sealed record Accepted(Guid Id, string TraceId);
}
