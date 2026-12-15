using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Tronee.Api.Technical;

internal static class HealthEndpoints
{
    public const string ReadyTag = "ready";
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    public static void MapTechnicalHealth(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health/live", (HttpContext context) =>
        {
            DisableCaching(context);
            return TypedResults.Ok(new HealthResponse("healthy"));
        }).WithName("Liveness");

        app.MapGet("/health/ready", ReadinessAsync)
            .WithName("Readiness")
            .Produces<HealthResponse>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<Results<Ok<HealthResponse>, JsonHttpResult<HealthResponse>>> ReadinessAsync(
        HttpContext context, HealthCheckService checks, HealthProbeMetrics metrics, CancellationToken cancellationToken)
    {
        DisableCaching(context);
        var report = await checks.CheckHealthAsync(check => check.Tags.Contains(ReadyTag), cancellationToken);
        metrics.Record(report);
        if (report.Status == HealthStatus.Healthy)
        {
            return TypedResults.Ok(new HealthResponse("healthy"));
        }

        return TypedResults.Json(new HealthResponse("unhealthy"), statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static void DisableCaching(HttpContext context) =>
        context.Response.Headers.CacheControl = "no-store";
}

internal sealed record HealthResponse(string Status);
