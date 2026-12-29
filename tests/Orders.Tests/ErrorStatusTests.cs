using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Orders.Core;

namespace Orders.Tests;

/// <summary>docs/signals-that-answer.md#2-errors-that-do-not-look-like-errors</summary>
public sealed class ErrorStatusTests
{
    [Fact]
    public void Broken_a_recorded_exception_leaves_the_status_unset()
    {
        var span = FailWith((activity, exception) => activity.AddException(exception));

        Assert.Contains(span.Events, x => x.Name == "exception");
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    public void Fixed_by_setting_the_status_as_well()
    {
        var span = FailWith((activity, exception) => activity.RecordFailure(exception));

        Assert.Contains(span.Events, x => x.Name == "exception");
        Assert.Equal(ActivityStatusCode.Error, span.Status);
    }

    [Fact]
    public void Still_unset_on_the_parent_a_failed_child_does_not_change_it()
    {
        var spans = new Captured<Activity>();
        using var tracing = Trace(spans);
        using (OrderTelemetry.Source.StartActivity("parent"))
        using (var child = OrderTelemetry.Source.StartActivity("child"))
        {
            child.RecordFailure(new InvalidOperationException("No stock."));
        }

        Assert.Equal(ActivityStatusCode.Unset, spans.Snapshot().Single(x => x.DisplayName == "parent").Status);
    }

    private static Activity FailWith(Action<Activity, Exception> record)
    {
        var spans = new Captured<Activity>();
        using var tracing = Trace(spans);
        using (var activity = OrderTelemetry.Source.StartActivity("handle order")!)
        {
            try
            {
                throw new InvalidOperationException("No stock.");
            }
            catch (InvalidOperationException exception)
            {
                record(activity, exception);
            }
        }

        return spans.Snapshot().Single();
    }

    private static TracerProvider Trace(ICollection<Activity> spans) =>
        Sdk.CreateTracerProviderBuilder().AddSource(OrderTelemetry.Name).AddInMemoryExporter(spans).Build();
}
