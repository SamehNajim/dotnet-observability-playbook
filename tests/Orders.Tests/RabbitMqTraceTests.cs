using System.Diagnostics;
using System.Text;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Orders.Core;
using RabbitMQ.Client;

namespace Orders.Tests;

/// <summary>docs/connected-traces.md#2-rabbitmq-headers</summary>
[Collection(Containers.Name)]
public sealed class RabbitMqTraceTests(RabbitMqFixture rabbit)
{
    [Fact]
    public async Task Broken_when_nobody_listens_to_the_publisher_source_no_header_is_written()
    {
        using var tracing = Trace([]);

        var (messages, publishers) = await PublishAsync(count: 1);

        Assert.True(publishers.Single().Recorded); // There was a trace to propagate.
        Assert.Null(TraceParent(messages.Single()));
    }

    [Fact]
    public async Task Fixed_by_adding_the_publisher_source_to_the_tracer_provider()
    {
        using var tracing = Trace([], RabbitMQActivitySource.PublisherSourceName);

        var (messages, publishers) = await PublishAsync(count: 1);

        Assert.Equal(publishers.Single().TraceId, Context(messages.Single()).TraceId);
    }

    [Fact]
    public async Task Broken_a_batch_with_one_parent_is_missing_from_the_other_traces()
    {
        var spans = new Captured<Activity>();
        using var tracing = Trace(spans, RabbitMQActivitySource.PublisherSourceName);
        var (messages, publishers) = await PublishAsync(count: 3);

        OrderTelemetry.Source.StartActivity("handle batch", ActivityKind.Consumer, Context(messages[0]))!.Dispose();

        var batch = spans.Snapshot().Single(x => x.DisplayName == "handle batch");
        Assert.Equal(1, publishers.Count(x => Reaches(batch, x)));
    }

    [Fact]
    public async Task Fixed_by_linking_the_batch_to_every_message()
    {
        var spans = new Captured<Activity>();
        using var tracing = Trace(spans, RabbitMQActivitySource.PublisherSourceName);
        var (messages, publishers) = await PublishAsync(count: 3);

        OrderTelemetry.Source.StartActivity("handle batch", ActivityKind.Consumer, parentContext: default,
            links: messages.Select(x => new ActivityLink(Context(x))))!.Dispose();

        var batch = spans.Snapshot().Single(x => x.DisplayName == "handle batch");
        Assert.Equal(3, publishers.Count(x => Reaches(batch, x)));
        Assert.DoesNotContain(batch.TraceId, publishers.Select(x => x.TraceId)); // A trace of its own.
    }

    private static bool Reaches(Activity batch, Activity publisher) =>
        batch.TraceId == publisher.TraceId || batch.Links.Any(x => x.Context.TraceId == publisher.TraceId);

    private static TracerProvider Trace(ICollection<Activity> spans, params string[] extraSources) =>
        Sdk.CreateTracerProviderBuilder()
            .AddSource(OrderTelemetry.Name)
            .AddSource(extraSources)
            .AddInMemoryExporter(spans)
            .Build();

    /// <summary>Publishes each message inside its own trace, then reads them back from the broker.</summary>
    private async Task<(List<BasicGetResult> Messages, List<Activity> Publishers)> PublishAsync(int count)
    {
        await using var publisher = await RabbitMqPublisher.ConnectAsync(rabbit.Uri);
        await using var connection = await rabbit.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.QueuePurgeAsync(OrderQueue.Name);

        var publishers = new List<Activity>();
        for (var i = 0; i < count; i++)
        {
            using var activity = OrderTelemetry.Source.StartActivity("place order")!;
            await publisher.PublishAsync(Guid.NewGuid(), "{}"u8.ToArray(), CancellationToken.None);
            publishers.Add(activity);
        }

        var messages = new List<BasicGetResult>();
        await Wait.UntilAsync(async () =>
        {
            if (await channel.BasicGetAsync(OrderQueue.Name, autoAck: true) is { } message)
            {
                messages.Add(message);
            }

            return messages.Count == count;
        });
        return (messages, publishers);
    }

    private static string? TraceParent(BasicGetResult message) =>
        message.BasicProperties.Headers?.TryGetValue("traceparent", out var value) == true
            ? Encoding.UTF8.GetString((byte[])value!)
            : null;

    private static ActivityContext Context(BasicGetResult message) =>
        ActivityContext.Parse(TraceParent(message)!, traceState: null);
}
