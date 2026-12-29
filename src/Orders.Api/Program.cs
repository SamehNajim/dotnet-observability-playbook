using System.Diagnostics;
using Npgsql;
using OpenTelemetry.Trace;
using Orders.Core;

var builder = WebApplication.CreateBuilder(args);
builder.AddOrders("orders-api");
builder.Services.AddSingleton<OrderStore>();
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddAspNetCoreInstrumentation(options =>
    options.Filter = context => !context.Request.Path.StartsWithSegments("/health")));

var app = builder.Build();
await app.Services.GetRequiredService<OrderStore>().EnsureSchemaAsync();

app.MapPost("/orders", async (PlaceOrder request, OrderStore store, ILogger<Program> logger, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.Sku) || request.Quantity < 1)
    {
        return Results.BadRequest("A sku and a quantity of at least 1 are required.");
    }

    var id = await store.PlaceAsync(request.Sku, request.Quantity, cancellationToken);
    OrderTelemetry.CountPlaced(request.Channel);
    logger.LogInformation("Accepted order {OrderId}", id);
    return Results.Accepted(value: new { id, traceId = Activity.Current?.TraceId.ToString() });
});

app.MapGet("/health/ready", async (NpgsqlDataSource db, CancellationToken cancellationToken) =>
{
    await using var command = db.CreateCommand("SELECT 1");
    await command.ExecuteScalarAsync(cancellationToken);
    return Results.Ok();
});

await app.RunAsync();

internal sealed record PlaceOrder(string? Sku, int Quantity, string? Channel);
