using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace MemoryWorkbench.Telemetry;

public static class MetricsRegistration
{
    public const string DefaultEndpoint = "http://127.0.0.1:4318/v1/metrics";

    public static IHostApplicationBuilder AddWorkbenchMetrics(this IHostApplicationBuilder builder, bool worker)
    {
        builder.Services.AddMetrics();
        builder.Services.AddSingleton<WorkbenchMetrics>();
        if (!builder.Configuration.GetValue<bool>("Metrics:Enabled"))
        {
            return builder;
        }

        if (!Uri.TryCreate(builder.Configuration["Metrics:Endpoint"], UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(endpoint.UserInfo)
            || !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
        {
            throw new InvalidOperationException("Metrics:Endpoint must be an absolute HTTP(S) metrics URI without credentials, query or fragment.");
        }

        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics
            .AddMeter(WorkbenchMetrics.MeterName)
            .SetResourceBuilder(ResourceBuilder.CreateEmpty().AddAttributes([
                new KeyValuePair<string, object>("service.name", worker ? "memory-workbench-worker" : "memory-workbench-api")]))
            .SetExemplarFilter(ExemplarFilterType.AlwaysOff)
            .AddOtlpExporter((options, reader) =>
            {
                // Explicit values isolate this metrics-only exporter from Aspire and ambient OTEL settings.
                options.Protocol = OtlpExportProtocol.HttpProtobuf;
                options.Endpoint = endpoint;
                options.Headers = string.Empty;
                options.TimeoutMilliseconds = 5_000;
                reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 10_000;
                reader.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds = 5_000;
            }));
        builder.Services.ConfigureOpenTelemetryMeterProvider((services, provider) =>
            {
                var factory = services.GetRequiredService<IMeterFactory>();
                provider.AddView(instrument =>
                {
                    if (instrument.Meter.Name != WorkbenchMetrics.MeterName || !ReferenceEquals(instrument.Meter.Scope, factory))
                    {
                        return MetricStreamConfiguration.Drop;
                    }

                    return instrument.Name switch
                    {
                        "mwb.http.requests" or "mwb.http.duration" => new MetricStreamConfiguration { TagKeys = ["operation", "result"] },
                        "mwb.maintenance.attempts" or "mwb.maintenance.duration" => new MetricStreamConfiguration { TagKeys = ["role", "outcome"] },
                        _ => MetricStreamConfiguration.Drop
                    };
                });
            });
        return builder;
    }
}
