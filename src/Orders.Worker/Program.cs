using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orders.Core;
using Orders.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.AddOrders("orders-worker");
builder.Services.AddSingleton<OrderStore>();
builder.Services.AddHostedService<OutboxWorker>();
await builder.Build().RunAsync();
