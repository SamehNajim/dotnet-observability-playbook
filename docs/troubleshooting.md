# Troubleshooting

Start from what you see.

| What you see | Likely cause | Check |
| --- | --- | --- |
| The trace stops at the database, and another starts in the worker | The outbox row has no trace context | `SELECT traceparent FROM outbox ORDER BY id DESC LIMIT 5`. See [the outbox](connected-traces.md#1-the-outbox) |
| The trace stops at the publisher | The message has no `traceparent` header | Look at the headers of one message. See [RabbitMQ headers](connected-traces.md#2-rabbitmq-headers) |
| The header is there, but the consumer starts a new trace | The consumer does not register the subscriber source | `AddSource("RabbitMQ.Client.Subscriber")` |
| Your own spans are missing, the library ones are there | `StartActivity` returns null because nobody listens to your source | The name in `AddSource` must match the `ActivitySource` name |
| Users report errors, but no trace has an error | The status was never set, or the trace was sampled out | [Errors](signals-that-answer.md#2-errors-that-do-not-look-like-errors), [sampling](signals-that-answer.md#4-sampling-that-drops-the-errors) |
| A metric has the right total, but a filter by tag returns too little | The cardinality limit was reached | Look for a series tagged `otel.metric.overflow`. See [metrics](signals-that-answer.md#1-metrics-tags-and-buckets) |
| Log lines have no trace ID | Scopes are not printed, or there was no current activity | [Logs](signals-that-answer.md#5-logs-you-cannot-join-to-a-trace) |

## Running the sample

- **Nothing in the dashboard.** The services send to `http://localhost:4317`. If another collector uses
  that port, change it in `docker-compose.yml` and in the three `appsettings.json` files. Metrics are sent
  once a minute, so they appear later than traces.
- **The worker or consumer stops at once.** They do not retry the first connection to RabbitMQ. Wait for
  `docker compose up -d --wait` to finish, then start them again.
- **The dashboard is empty after a restart.** It keeps telemetry in memory only.
- **The API stops with "address already in use".** Another program uses port 5280. Pick a free port with
  `dotnet run --no-build --project src/Orders.Api --urls http://localhost:5281`.
