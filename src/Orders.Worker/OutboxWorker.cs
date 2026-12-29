using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orders.Core;

namespace Orders.Worker;

public sealed class OutboxWorker(
    NpgsqlDataSource db, OrderStore store, IConfiguration configuration, ILoggerFactory loggers) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await store.EnsureSchemaAsync(stoppingToken);
        var uri = new Uri(configuration["RabbitMq:Uri"] ?? throw new InvalidOperationException("RabbitMq:Uri is not set."));
        await using var publisher = await RabbitMqPublisher.ConnectAsync(uri, stoppingToken);
        var dispatcher = new OutboxDispatcher(db, publisher, loggers.CreateLogger<OutboxDispatcher>());

        while (!stoppingToken.IsCancellationRequested)
        {
            if (await dispatcher.DispatchAsync(stoppingToken) == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
            }
        }
    }
}
