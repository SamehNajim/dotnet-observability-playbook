using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Orders.Core;

namespace Orders.Tests;

/// <summary>docs/signals-that-answer.md#4-sampling-that-drops-the-errors</summary>
public sealed class SamplingTests : IDisposable
{
    private readonly Func<ActivityTraceId>? _originalGenerator = Activity.TraceIdGenerator;

    public SamplingTests()
    {
        // The ratio sampler decides from the trace ID. Fixed IDs make the counts repeatable.
        var random = new Random(42);
        Activity.TraceIdGenerator = () =>
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            return ActivityTraceId.CreateFromBytes(bytes);
        };
    }

    public void Dispose() => Activity.TraceIdGenerator = _originalGenerator;

    [Fact]
    public void Broken_head_sampling_drops_failed_traces_like_any_other()
    {
        var spans = new Captured<Activity>();
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(OrderTelemetry.Name)
            .SetSampler(TenPercent)
            .AddInMemoryExporter(spans)
            .Build();

        Run(requests: 1000, failures: 20);

        Assert.Equal(2, Failed(spans)); // Of 20.
        Assert.Equal(168, spans.Snapshot().Length); // Of 2000: 84 traces with two spans each.
    }

    [Fact]
    public void Fixed_by_recording_everything_and_exporting_failed_spans_as_well()
    {
        var spans = new Captured<Activity>();
        using var tracing = KeepFailures(spans);

        Run(requests: 1000, failures: 20);

        Assert.Equal(20, Failed(spans));
        Assert.Equal(168 + 18, spans.Snapshot().Length); // The same sample, plus the 18 failures it missed.
    }

    [Fact]
    public void Still_incomplete_the_rescued_spans_arrive_without_their_parent()
    {
        var spans = new Captured<Activity>();
        using var tracing = KeepFailures(spans);

        Run(requests: 1000, failures: 20);

        var exported = spans.Snapshot();
        var orphans = exported.Count(x => x.ParentSpanId != default && exported.All(p => p.SpanId != x.ParentSpanId));
        Assert.Equal(18, orphans);
    }

    private static TracerProvider KeepFailures(ICollection<Activity> spans) =>
        Sdk.CreateTracerProviderBuilder()
            .AddSource(OrderTelemetry.Name)
            .SetSampler(new RecordAllSampler(TenPercent))
            .AddProcessor(new KeepFailedSpans()) // Before the exporter, which skips spans that are not sampled.
            .AddInMemoryExporter(spans)
            .Build();

    private static Sampler TenPercent => new ParentBasedSampler(new TraceIdRatioBasedSampler(0.1));

    private static int Failed(Captured<Activity> spans) =>
        spans.Snapshot().Count(x => x.Status == ActivityStatusCode.Error);

    private static void Run(int requests, int failures)
    {
        for (var i = 0; i < requests; i++)
        {
            using var request = OrderTelemetry.Source.StartActivity("request");
            using var work = OrderTelemetry.Source.StartActivity("work");
            if (i < failures)
            {
                work.RecordFailure(new InvalidOperationException("No stock."));
            }
        }
    }

    /// <summary>Turns "drop" into "record, but do not export", so that the span exists when it fails.</summary>
    private sealed class RecordAllSampler(Sampler inner) : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
        {
            var result = inner.ShouldSample(samplingParameters);
            return result.Decision == SamplingDecision.Drop ? new SamplingResult(SamplingDecision.RecordOnly) : result;
        }
    }

    private sealed class KeepFailedSpans : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data)
        {
            if (data.Status == ActivityStatusCode.Error)
            {
                data.ActivityTraceFlags |= ActivityTraceFlags.Recorded;
            }
        }
    }
}
