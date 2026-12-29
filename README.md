# .NET observability playbook, with tests

Your services have traces, metrics and logs, and during an incident they still do not tell you what
happened. This repository shows common reasons. For each one, a test shows the telemetry **broken** and
another shows it **fixed**.

If a claim in the guides stops being true, a test fails.

| Question you cannot answer | What the test shows | Fix |
| --- | --- | --- |
| [What happened after the request?](docs/connected-traces.md#1-the-outbox) | The trace ends at the outbox table | Store `traceparent` in the row |
| [Who published this message?](docs/connected-traces.md#2-rabbitmq-headers) | The message has no `traceparent` header, and nothing warns you | Register the client's activity sources |
| [Which batch handled my order?](docs/connected-traces.md#3-batches-links-not-a-parent) | The batch is reachable from 1 of 3 traces | Links instead of a parent |
| [How many orders per channel?](docs/signals-that-answer.md#1-metrics-tags-and-buckets) | 3,000 order IDs: 2,000 series, and 1,000 orders without their tag | Tags from a fixed set |
| [How long do events wait?](docs/signals-that-answer.md#1-metrics-tags-and-buckets) | 0.2, 0.9 and 4 seconds fall in the same bucket | Boundaries that match the unit |
| [What failed?](docs/signals-that-answer.md#2-errors-that-do-not-look-like-errors) | A span with an exception and the status `Unset` | Set the status too |
| [Where is the real traffic?](docs/signals-that-answer.md#3-noise) | A trace for each health probe and each empty poll | Filter, and suppress |
| [Why is there no trace of the error?](docs/signals-that-answer.md#4-sampling-that-drops-the-errors) | 10% sampling keeps 2 of 20 failures | Keep failed spans; tail sampling for whole traces |
| [Which logs belong to this trace?](docs/signals-that-answer.md#5-logs-you-cannot-join-to-a-trace) | JSON console logs without a trace ID | Include scopes, use message templates |

In an incident, start with the [troubleshooting page](docs/troubleshooting.md).

## Run the tests

You need the .NET 10 SDK and Docker. The tests start their own PostgreSQL and RabbitMQ containers.

```bash
dotnet test
```

Some topics need no containers:

```bash
dotnet test --filter "FullyQualifiedName~MetricTests"
```

Tests whose names start with `Broken_` pass when the failure happens. `Still_` tests show what a fix does
not solve.

## See one trace across three processes

The sample is a small order flow: an API writes an order and an outbox row to PostgreSQL, a worker
publishes the row to RabbitMQ, and a consumer handles it.

```bash
docker compose up -d --wait
dotnet build
```

Then start each service in its own terminal:

```bash
dotnet run --no-build --project src/Orders.Api
dotnet run --no-build --project src/Orders.Worker
dotnet run --no-build --project src/Orders.Consumer
```

Place one order that works and one that fails:

```bash
curl -X POST http://localhost:5280/orders -H "Content-Type: application/json" -d '{"sku":"KEYBOARD","quantity":1,"channel":"web"}'
curl -X POST http://localhost:5280/orders -H "Content-Type: application/json" -d '{"sku":"ALWAYS-FAILS","quantity":1,"channel":"web"}'
```

Open the [Aspire dashboard](https://aspire.dev/dashboard/standalone/) at <http://localhost:18888/traces>.
The first order is one trace:

```text
orders-api       POST /orders
orders-api         postgresql
orders-worker      dispatch outbox message
orders-worker        publish orders.placed
orders-consumer        deliver orders.placed
orders-consumer          handle order
orders-consumer            postgresql
```

In the second trace, `handle order` has the status `Error`. The response to each `curl` has the trace ID,
and the same ID is in the logs of all three services.

Stop everything with Ctrl+C in each terminal, then `docker compose down`.

## Layout

| Path | Content |
| --- | --- |
| `src/Orders.Core` | Order store, outbox, publisher, and the shared telemetry setup in `OrdersHost.cs` |
| `src/Orders.Api`, `Orders.Worker`, `Orders.Consumer` | The three processes |
| `tests/Orders.Tests` | One file per topic, plus `OrderFlowTests.cs` for the whole path |
| `docs` | [Connected traces](docs/connected-traces.md), [signals](docs/signals-that-answer.md), [troubleshooting](docs/troubleshooting.md), [ADR 1](docs/adr/0001-parent-for-single-messages-links-for-batches.md) |

## Scope

This is a lab, not a production case study. All data is made up. The tests assert counts and span
relationships rather than timings, so the results do not depend on your machine.

The order flow is as small as it can be while still being correct. It has no authentication, no database
migrations and no delayed retries, and a failed message goes straight to a dead-letter queue. The compose
file has no passwords and is for local use only.

Sister repository: [dotnet-failure-modes](https://github.com/SamehMohamedEl-Sayed/dotnet-failure-modes)
does the same for concurrency, redelivery and load.

## License

[MIT](LICENSE)
