using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace MemoryWorkbench.Telemetry;

public enum MaintenanceOutcome { Returned, Reused, Failed, Cancelled }
public enum MaintenanceMetricRole { Curator, Verifier, Other }

public sealed class WorkbenchMetrics
{
    public const string MeterName = "MemoryWorkbench";
    private readonly Counter<long> requests;
    private readonly Histogram<double> requestDuration;
    private readonly Counter<long> attempts;
    private readonly Histogram<double> maintenanceDuration;

    public WorkbenchMetrics(IMeterFactory factory)
    {
        var meter = factory.Create(MeterName);
        requests = meter.CreateCounter<long>("mwb.http.requests", "requests");
        requestDuration = meter.CreateHistogram<double>("mwb.http.duration", "s");
        attempts = meter.CreateCounter<long>("mwb.maintenance.attempts", "attempts");
        maintenanceDuration = meter.CreateHistogram<double>("mwb.maintenance.duration", "s");
    }

    public void RecordMaintenance(MaintenanceMetricRole role, MaintenanceOutcome outcome, long started)
    {
        var tags = new TagList
        {
            { "role", role switch { MaintenanceMetricRole.Curator => "curator", MaintenanceMetricRole.Verifier => "verifier", _ => "other" } },
            { "outcome", outcome switch { MaintenanceOutcome.Returned => "returned", MaintenanceOutcome.Reused => "reused", MaintenanceOutcome.Cancelled => "cancelled", _ => "failed" } }
        };
        // An observational listener must never replace the business result or exception.
        try
        {
            attempts.Add(1, tags);
            maintenanceDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        }
        catch { }
    }

    internal void RecordHttp(HttpContext context, long started, string? exceptionResult)
    {
        var tags = new TagList
        {
            { "operation", Operation(context.Request) },
            { "result", exceptionResult ?? Result(context.Response.StatusCode) }
        };
        try
        {
            requests.Add(1, tags);
            requestDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        }
        catch { }
    }

    private static string Operation(HttpRequest request) => (request.Method, request.Path.Value) switch
    {
        ("GET", "/health") => "health",
        ("GET", "/api/context") => "project_context",
        ("POST", "/api/memory/submissions") => "memory_submit",
        ("POST", _) when request.HttpContext.GetEndpoint() is Microsoft.AspNetCore.Routing.RouteEndpoint { RoutePattern.RawText: "/internal/memory/{memoryId}/schedule" } => "maintenance_schedule",
        _ => "other"
    };

    private static string Result(int status) => status switch
    {
        202 => "accepted", >= 200 and < 400 => "success",
        401 or 403 => "denied", 404 => "not_found", 409 => "conflict", 413 => "too_large",
        >= 400 and < 500 => "client_error", >= 500 => "server_error", _ => "other"
    };
}

public static class WorkbenchMetricsMiddleware
{
    public static IApplicationBuilder UseWorkbenchMetrics(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var metrics = context.RequestServices.GetRequiredService<WorkbenchMetrics>();
            var started = Stopwatch.GetTimestamp();
            string? exceptionResult = null;
            try { await next(context); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                exceptionResult = "cancelled";
                throw;
            }
            catch
            {
                exceptionResult = "error";
                throw;
            }
            finally { metrics.RecordHttp(context, started, exceptionResult); }
        });
}
