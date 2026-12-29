# Signals that answer the question

The telemetry arrives, but it does not help. Each section describes the failure, the fix, and what the
fix does *not* cover.

## 1. Metrics: tags and buckets

[`MetricTests.cs`](../tests/Orders.Tests/MetricTests.cs)

**Tags.** Every distinct combination of tag values is a separate time series. With an order ID as a tag,
1,000 orders make 1,000 series.

It gets worse above the limit. The OpenTelemetry .NET SDK keeps 2,000 combinations per metric
[by default](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/docs/metrics/README.md) and
adds everything else to one series tagged `otel.metric.overflow`. In the test, 1,000 of 3,000 orders end
up there. The total is still right. Any query that filters by the tag is not.

**Fix:** use tags with a small, fixed set of values, and map anything that comes from a caller.

```csharp
var tag = channel is "web" or "mobile" ? channel : "other";
```

Put the order ID on the span and in the log, where one more value costs nothing extra.

**Buckets.** The [default histogram boundaries](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/metrics-instrumentation#using-advice-to-customize-histogram-instruments)
start at 0, 5, 10. For a duration in seconds, delays of 0.2, 0.9 and 4 seconds all land in one bucket, so
a percentile over them means nothing.

**Fix:** give the histogram boundaries that match its unit, with `InstrumentAdvice<double>`.

**Not covered:** combinations. Three tags with 20 values each can still make 8,000 series. Multiply before
you add a tag, and remember that each histogram series stores all of its buckets.

## 2. Errors that do not look like errors

[`ErrorStatusTests.cs`](../tests/Orders.Tests/ErrorStatusTests.cs)

`activity.AddException(exception)` adds an event to the span. It does not change the span's status, which
stays `Unset`. A search for failed spans does not find it.

**Fix:** [set both](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/docs/trace/reporting-exceptions/README.md).

```csharp
activity?.AddException(exception);
activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
```

**Not covered:**

- **Parents.** A failed child does not mark its parent, as the third test shows. That is correct if the
  parent recovered. If it did not, it has to set its own status.
- **Sensitive data.** Exception messages and stack traces are exported as they are.

## 3. Noise

[`NoiseTests.cs`](../tests/Orders.Tests/NoiseTests.cs)

**Health checks.** Ten probes that each run one query make 10 traces and 20 spans.

**Fix:** filter the request. With the default sampler,
[its child spans are dropped too](https://github.com/open-telemetry/opentelemetry-dotnet-contrib/blob/main/src/OpenTelemetry.Instrumentation.AspNetCore/README.md).

```csharp
options.Filter = context => !context.Request.Path.StartsWithSegments("/health");
```

**Polling.** A worker that polls an empty outbox makes a trace per poll, all day. There is no request to
filter here.

**Fix:** suppress instrumentation around the poll, and turn it on again for each message that is found.

```csharp
using var quiet = SuppressInstrumentationScope.Begin();
// ... read the batch ...
using var traced = SuppressInstrumentationScope.Begin(false);
// ... publish one message ...
```

**Not covered:** you no longer see a slow health check or a slow poll as a trace. Use a metric for those.

## 4. Sampling that drops the errors

[`SamplingTests.cs`](../tests/Orders.Tests/SamplingTests.cs)

Head sampling decides when the trace starts, before anything has failed. In the test, a 10% sampler sees
1,000 requests of which 20 fail. It keeps 84 traces, and 2 of the failures.

**A partial fix, inside the process:** record every span, and let a processor mark failed ones for export.
All 20 failed spans are exported.

**Not covered:** the rest of the trace. The third test shows that the 18 rescued spans arrive without
their parent, and other services do not know that they should keep their part. You also pay to record
every span.

To keep the *whole* trace of a failed request, the decision has to come after the trace has ended. That is
[tail sampling](https://opentelemetry.io/docs/concepts/sampling/), usually in the OpenTelemetry Collector
with its [tail sampling processor](https://opentelemetry.io/docs/collector/components/processor/). It has to
hold spans in memory until it decides. This repository does not run a collector, so it has no test for
that. The sample application exports every trace.

## 5. Logs you cannot join to a trace

[`LogCorrelationTests.cs`](../tests/Orders.Tests/LogCorrelationTests.cs)

**The trace ID is missing.** The .NET host puts the trace ID in a log scope. The JSON console formatter
does not print scopes by default, so the ID never reaches the log file.

**Fix:** `AddJsonConsole(options => options.IncludeScopes = true)`. Logs sent through the OpenTelemetry
provider do not need this. They carry the trace ID as a field.

**The order ID is only text.** `LogInformation($"Accepted order {id}")` produces a string. There is no
field to filter on.

**Fix:** use a [message template](https://learn.microsoft.com/en-us/dotnet/core/extensions/logging/overview#log-message-template):
`LogInformation("Accepted order {OrderId}", id)`.

**Not covered:** sampling. A log line can carry the ID of a trace that was never exported.
