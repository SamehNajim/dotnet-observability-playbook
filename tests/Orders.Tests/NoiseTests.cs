using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Trace;
using Orders.Core;

namespace Orders.Tests;

/// <summary>docs/signals-that-answer.md#3-noise</summary>
[Collection(Containers.Name)]
public sealed class NoiseTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Broken_every_health_probe_is_a_trace()
    {
        var spans = await ProbeAsync(probes: 10, services =>
            services.PostConfigureAll<AspNetCoreTraceInstrumentationOptions>(options => options.Filter = null));

        Assert.Equal(10, spans.Select(x => x.TraceId).Distinct().Count());
        Assert.Equal(20, spans.Length); // The request and its database query.
    }

    [Fact]
    public async Task Fixed_by_filtering_the_request_which_also_drops_its_children()
    {
        var spans = await ProbeAsync(probes: 10);

        Assert.Empty(spans);
    }

    [Fact]
    public async Task Broken_polling_an_empty_outbox_is_a_trace_per_poll()
    {
        var spans = await PollAsync(async (db, _) =>
        {
            await using var command = db.CreateCommand("SELECT id FROM outbox WHERE sent_at IS NULL LIMIT 20");
            await command.ExecuteNonQueryAsync();
        });

        Assert.Equal(10, spans.Select(x => x.TraceId).Distinct().Count());
    }

    [Fact]
    public async Task Fixed_by_suppressing_instrumentation_around_the_poll()
    {
        var spans = await PollAsync((_, dispatcher) => dispatcher.DispatchAsync());

        Assert.Empty(spans);
    }

    private async Task<Activity[]> ProbeAsync(int probes, Action<IServiceCollection>? configure = null)
    {
        await using var api = new ApiFactory(await postgres.CreateDatabaseAsync(), configure);
        using var client = api.CreateClient();
        for (var i = 0; i < probes; i++)
        {
            (await client.GetAsync("/health/ready")).EnsureSuccessStatusCode();
        }

        await api.DisposeAsync(); // The server span can end after the client has its response.
        return api.Spans.Snapshot();
    }

    private async Task<Activity[]> PollAsync(Func<NpgsqlDataSource, OutboxDispatcher, Task> poll)
    {
        await using var db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await new OrderStore(db).EnsureSchemaAsync();
        var dispatcher = new OutboxDispatcher(db, new NoBroker(), NullLogger<OutboxDispatcher>.Instance);

        var spans = new Captured<Activity>();
        using var tracing = Sdk.CreateTracerProviderBuilder().AddSource("Npgsql").AddInMemoryExporter(spans).Build();
        for (var i = 0; i < 10; i++)
        {
            await poll(db, dispatcher);
        }

        return spans.Snapshot();
    }
}
