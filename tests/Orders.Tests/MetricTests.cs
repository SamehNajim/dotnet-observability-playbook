using System.Diagnostics.Metrics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Orders.Core;

namespace Orders.Tests;

/// <summary>docs/signals-that-answer.md#1-metrics-tags-and-buckets</summary>
public sealed class MetricTests
{
    [Fact]
    public void Broken_an_order_id_tag_makes_one_time_series_per_order()
    {
        var series = CountByOrderId(orders: 1000);

        Assert.Equal(1000, series.Count);
    }

    [Fact]
    public void Broken_above_the_sdk_limit_the_remaining_orders_lose_their_tag()
    {
        var series = CountByOrderId(orders: 3000);

        var overflow = series.Single(x => x.Tags.ContainsKey("otel.metric.overflow"));
        Assert.Equal(2000, series.Count - 1);
        Assert.Equal(1000, overflow.Sum);
    }

    [Fact]
    public void Fixed_by_mapping_the_tag_to_a_fixed_set_of_values()
    {
        var series = Collect(OrderTelemetry.Name, () =>
        {
            for (var i = 0; i < 1000; i++)
            {
                // The channel is caller input. Half of these are "web", the others are all different.
                OrderTelemetry.CountPlaced(i % 2 == 0 ? "web" : $"partner-{i}");
            }
        });

        Assert.Equal(["other", "web"], series.Select(x => (string)x.Tags["order.channel"]!).Order());
        Assert.Equal(1000, series.Sum(x => x.Sum));
    }

    [Fact]
    public void Broken_default_buckets_cannot_tell_a_short_delay_from_a_long_one()
    {
        using var meter = new Meter("Orders.DefaultBuckets");
        var delay = meter.CreateHistogram<double>("orders.outbox.delay", "s");

        var buckets = Buckets(meter.Name, () => Array.ForEach(Delays, x => delay.Record(x.TotalSeconds)));

        Assert.Equal([5], buckets); // "Somewhere between 0 and 5 seconds", three times.
    }

    [Fact]
    public void Fixed_by_bucket_boundaries_that_match_the_unit()
    {
        var buckets = Buckets(OrderTelemetry.Name, () => Array.ForEach(Delays, OrderTelemetry.RecordOutboxDelay));

        Assert.Equal([0.25, 1, 5], buckets);
    }

    private static TimeSpan[] Delays =>
        [TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(4)];

    /// <summary>The upper bounds of the buckets that received a measurement.</summary>
    private static List<double> Buckets(string meter, Action record)
    {
        var metrics = new List<Metric>();
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(meter).AddInMemoryExporter(metrics).Build();
        record();
        provider.ForceFlush();

        var used = new List<double>();
        foreach (ref readonly var point in metrics.Single(x => x.Name == "orders.outbox.delay").GetMetricPoints())
        {
            foreach (var bucket in point.GetHistogramBuckets())
            {
                if (bucket.BucketCount > 0)
                {
                    used.Add(bucket.ExplicitBound);
                }
            }
        }

        return used;
    }

    private static List<Series> CountByOrderId(int orders)
    {
        using var meter = new Meter("Orders.HighCardinality");
        var placed = meter.CreateCounter<long>("orders.placed");
        return Collect(meter.Name, () =>
        {
            for (var i = 0; i < orders; i++)
            {
                placed.Add(1, new KeyValuePair<string, object?>("order.id", i));
            }
        });
    }

    private static List<Series> Collect(string meter, Action record)
    {
        var metrics = new List<Metric>();
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(meter).AddInMemoryExporter(metrics).Build();
        record();
        provider.ForceFlush();

        var series = new List<Series>();
        foreach (ref readonly var point in metrics.Single(x => x.Name == "orders.placed").GetMetricPoints())
        {
            var tags = new Dictionary<string, object?>();
            foreach (var tag in point.Tags)
            {
                tags[tag.Key] = tag.Value;
            }

            series.Add(new Series(tags, point.GetSumLong()));
        }

        return series;
    }

    private sealed record Series(Dictionary<string, object?> Tags, long Sum);
}
