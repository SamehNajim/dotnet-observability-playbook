using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orders.Consumer;
using Orders.Core;

var builder = Host.CreateApplicationBuilder(args);
builder.AddOrders("orders-consumer");
builder.Services.AddSingleton<OrderStore>();
builder.Services.AddHostedService<OrderConsumer>();
await builder.Build().RunAsync();
