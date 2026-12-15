using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Tronee.Api.Technical;

internal sealed class HealthProbeMetrics(IMeterFactory meterFactory)
{
    private readonly Histogram<double> duration = meterFactory.Create("Tronee.Api")
        .CreateHistogram<double>("tronee.health.probe.duration", unit: "s");

    public void Record(HealthReport report)
    {
        foreach (var (name, entry) in report.Entries)
        {
            duration.Record(entry.Duration.TotalSeconds, new("dependency", name), new("status", entry.Status.ToString()));
        }
    }
}
