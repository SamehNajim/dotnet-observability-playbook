# Connected traces

An order goes through three processes. This guide is about the two places where its trace can break:
the outbox table and the broker. Each section describes the failure, the fix, and what the fix does
*not* cover.

```mermaid
sequenceDiagram
    participant C as Client
    participant A as orders-api
    participant P as PostgreSQL
    participant W as orders-worker
    participant R as RabbitMQ
    participant H as orders-consumer

    C->>A: POST /orders
    A->>P: order + outbox row with traceparent
    A-->>C: 202 and the trace ID
    Note over P,W: gap 1: another process, later
    W->>P: read waiting rows
    W->>R: publish with a traceparent header
    Note over R,H: gap 2: another process, later
    R->>H: deliver
    H->>P: mark the order as handled
```

Within a process, `Activity.Current` follows `async` calls by itself. Across a gap, the context has to
be written down as data. The usual format is [W3C Trace Context](https://www.w3.org/TR/trace-context/):
`traceparent` holds the trace ID, the parent span ID and the sampled flag.

## 1. The outbox

[`OutboxTraceTests.cs`](../tests/Orders.Tests/OutboxTraceTests.cs)

The request saves an event and returns. The worker finds the row later and publishes it. The worker has
no current activity, so it starts a new trace. You end up with one trace that stops at the database and
another that starts from nowhere, and nothing that joins them.

**Fix:** store the context in the outbox row, and use it as the parent when dispatching.

```csharp
// API, in the same transaction as the order
command.Parameters.AddWithValue("traceparent", (object?)Activity.Current?.Id ?? DBNull.Value);

// Worker
ActivityContext.TryParse(message.TraceParent, message.TraceState, isRemote: true, out var parent);
using var activity = source.StartActivity("dispatch outbox message", ActivityKind.Internal, parent);
```

If the row has no context, `TryParse` returns false, `parent` is empty and the worker starts a new
trace. Old rows still work after you add the columns.

**Not covered:**

- **Baggage.** It is not part of `traceparent`. The third test shows it missing on the other side. If a
  consumer needs a value, put it in the event.
- **Long waits.** An event that waits an hour makes a trace that is an hour long. The
  `orders.outbox.delay` histogram answers "is the outbox behind?" better than a trace does.
- **Retries.** Every failed attempt to publish adds another dispatch span to the same trace.

## 2. RabbitMQ headers

[`RabbitMqTraceTests.cs`](../tests/Orders.Tests/RabbitMqTraceTests.cs)

RabbitMQ.Client 7 can write and read the `traceparent` header for you. It does so only when something
listens to its publisher activity source. If the source is not registered, the message leaves without a
header, even though there is a current activity. Nothing is logged.

**Fix:** register both sources. The publisher needs the first and the consumer needs the second.

```csharp
tracing.AddSource(
    RabbitMQActivitySource.PublisherSourceName,    // "RabbitMQ.Client.Publisher"
    RabbitMQActivitySource.SubscriberSourceName);  // "RabbitMQ.Client.Subscriber"
```

The consumer callback then runs inside a `deliver` span whose parent is the publish span, so your own
spans and logs need no extra code.

**Not covered:** other clients and older versions. This was tested with RabbitMQ.Client 7.3.1. To check
your own system, look at the headers of one real message before you change any code.

## 3. Batches: links, not a parent

A span has one parent. If a consumer handles three messages from three requests in one span and takes the
first message's context as the parent, the other two requests have no sign of the work done for them. In
the test, the batch is reachable from 1 of 3 traces.

**Fix:** start the batch span in a trace of its own and add one `ActivityLink` per message.

```csharp
source.StartActivity("handle batch", ActivityKind.Consumer, parentContext: default,
    links: messages.Select(x => new ActivityLink(ContextOf(x))));
```

All 3 traces are now reachable from the batch. The OpenTelemetry
[messaging conventions](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-spans/) use links
by default for this reason. [ADR 1](adr/0001-parent-for-single-messages-links-for-batches.md) explains
why this repository still uses a parent for single messages.

**Not covered:** the way back. The link is stored on the batch span. Whether you can go from a request to
the batch that handled it depends on your trace viewer.
