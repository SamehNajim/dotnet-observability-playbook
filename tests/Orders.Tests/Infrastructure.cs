using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenTelemetry.Trace;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace Orders.Tests;

/// <summary>
/// One PostgreSQL and one RabbitMQ for the whole run. Activity sources are shared by the process,
/// so the tests also run one at a time (see xunit.runner.json).
/// </summary>
[CollectionDefinition(Name)]
public sealed class Containers : ICollectionFixture<PostgresFixture>, ICollectionFixture<RabbitMqFixture>
{
    public const string Name = "Containers";
}

/// <summary>Every test gets its own empty database.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        // The readiness check runs inside the container. The port on the host can open later.
        await Wait.UntilNoErrorAsync<NpgsqlException>(async () =>
        {
            await using var connection = new NpgsqlConnection(_container.GetConnectionString() + ";Pooling=false;Timeout=5");
            await connection.OpenAsync();
        });
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"t{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(_container.GetConnectionString() + ";Pooling=false");
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
        await command.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

public sealed class RabbitMqFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4.1-management-alpine").Build();

    public Uri Uri => new(_container.GetConnectionString());

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await Wait.UntilNoErrorAsync<BrokerUnreachableException>(async () =>
        {
            await using var connection = await ConnectAsync();
        });
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public Task<IConnection> ConnectAsync() => new ConnectionFactory { Uri = Uri }.CreateConnectionAsync();
}

/// <summary>The real API in memory, exporting its spans to <see cref="Spans"/>.</summary>
public sealed class ApiFactory(string connectionString, Action<IServiceCollection>? configure = null)
    : WebApplicationFactory<Program>
{
    public Captured<Activity> Spans { get; } = [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Orders", connectionString);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "");
        builder.ConfigureTestServices(services =>
        {
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddInMemoryExporter(Spans));
            configure?.Invoke(services);
        });
    }
}

/// <summary>Exporters write from other threads, so reads take a copy under the same lock.</summary>
public sealed class Captured<T> : Collection<T>
{
    private readonly Lock _lock = new();

    public T[] Snapshot()
    {
        lock (_lock)
        {
            return [.. Items];
        }
    }

    protected override void InsertItem(int index, T item)
    {
        lock (_lock)
        {
            base.InsertItem(Items.Count, item);
        }
    }
}

public static class Wait
{
    public static async Task UntilAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("The condition was not met in 30 seconds.");
    }

    public static async Task UntilNoErrorAsync<TException>(Func<Task> action) where TException : Exception
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (TException) when (attempt < 30)
            {
                await Task.Delay(500);
            }
        }
    }
}
