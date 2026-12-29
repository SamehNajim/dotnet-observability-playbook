using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Orders.Core;

public static class OrderTelemetry
{
    public const string Name = "Orders";

    private static readonly Meter Meter = new(Name);

    private static readonly Counter<long> Placed =
        Meter.CreateCounter<long>("orders.placed", "{order}", "Orders accepted by the API.");

    private static readonly Histogram<double> OutboxDelay =
        Meter.CreateHistogram("orders.outbox.delay", "s", "Time an event waited in the outbox.",
            advice: new InstrumentAdvice<double>
            {
                // The SDK default starts at 0, 5, 10. In seconds, that puts every normal delay in one bucket.
                HistogramBucketBoundaries = [0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 1800],
            });

    public static ActivitySource Source { get; } = new(Name);

    /// <summary>
    /// The channel comes from the caller, so it is mapped to a fixed set before it becomes a tag.
    /// Each distinct tag value is a new time series.
    /// </summary>
    public static void CountPlaced(string? channel) =>
        Placed.Add(1, new KeyValuePair<string, object?>("order.channel", channel is "web" or "mobile" ? channel : "other"));

    public static void RecordOutboxDelay(TimeSpan delay) => OutboxDelay.Record(delay.TotalSeconds);

    /// <summary>AddException only adds an event. The status is what error searches and error rates use.</summary>
    public static void RecordFailure(this Activity? activity, Exception exception)
    {
        activity?.AddException(exception);
        activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
    }
}
