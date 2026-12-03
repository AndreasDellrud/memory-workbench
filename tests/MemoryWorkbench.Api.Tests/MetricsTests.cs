using OpenTelemetry;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using MemoryWorkbench.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Fact]
    public async Task Metrics_observe_real_auth_failure_and_generic_server_failure_without_content()
    {
        await using var app = new CompanionApp(failRepository: true, configureSettings: UseUnavailableDatabase);
        using var client = app.CreateClient();
        using var capture = new MetricCapture(app.Services.GetRequiredService<IMeterFactory>());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/context?project=sentinel-private-project")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/sentinel-private-path?secret=sentinel-private-query")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await client.GetAsync("/api/context?project=" + app.Project)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(new[] { "denied", "denied", "server_error", "server_error" }, capture.Values.Where(v => v.Name == "mwb.http.requests").Select(v => v.Tags["result"]));
        Assert.All(capture.Values, v =>
        {
            Assert.Equal(new[] { "operation", "result" }, v.Tags.Keys.Order());
            Assert.DoesNotContain("sentinel", string.Join(",", v.Tags.Values));
            Assert.True(v.Value >= 0);
        });
        Assert.Contains(capture.Values, v => v.Name == "mwb.http.duration" && v.Unit == "s");
        Assert.Contains(capture.Values, v => v.Name == "mwb.http.requests" && v.Tags["operation"] == "other");
    }

    [Fact]
    public async Task Unavailable_metrics_receiver_does_not_change_http_outcomes()
    {
        await using var app = new CompanionApp(configureSettings: settings =>
        {
            UseUnavailableDatabase(settings);
            settings["Metrics:Enabled"] = "true";
            settings["Metrics:Endpoint"] = "http://127.0.0.1:1/v1/metrics";
        });
        using var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/context?project=sentinel")).StatusCode);
        Assert.False(app.Services.GetRequiredService<MeterProvider>().ForceFlush(5_000));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health")).StatusCode);
    }

    private static void UseUnavailableDatabase(Dictionary<string, string?> settings) =>
        settings["ConnectionStrings:workbench"] = "Host=127.0.0.1;Port=1;Database=unavailable;Username=unused;Timeout=1";

    [PostgreSqlFact]
    public async Task Metrics_count_submission_retries_and_conflicts_as_requests()
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        using var capture = new MetricCapture(app.Services.GetRequiredService<IMeterFactory>());
        var submission = Observation(app.Project, "metric-sentinel-id");
        using var first = await client.PostAsJsonAsync("/api/memory/submissions", submission, Json);
        using var retry = await client.PostAsJsonAsync("/api/memory/submissions", submission, Json);
        using var conflict = await client.PostAsJsonAsync("/api/memory/submissions", submission with { Text = "sentinel changed content" }, Json);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(first.StatusCode, retry.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(new[] { "accepted", "accepted", "conflict" }, capture.Values.Where(v => v.Name == "mwb.http.requests").Select(v => v.Tags["result"]));
        Assert.All(capture.Values.Where(v => v.Name.StartsWith("mwb.http.", StringComparison.Ordinal)),
            v => Assert.Equal("memory_submit", v.Tags["operation"]));
    }
}

public sealed class MetricsConfigurationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void Default_and_disabled_export_ignore_invalid_endpoint(string? enabled)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Metrics:Enabled"] = enabled,
            ["Metrics:Endpoint"] = "sentinel-invalid",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:1"
        });
        builder.AddWorkbenchMetrics();
        using var host = builder.Build();
        Assert.Null(host.Services.GetService<MeterProvider>());
    }

    [Theory]
    [InlineData("sentinel-invalid")]
    [InlineData("http://user:secret@localhost/v1/metrics")]
    [InlineData("http://localhost/v1/metrics?secret=sentinel")]
    public void Enabled_malformed_endpoint_fails_without_repeating_input(string endpoint)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Metrics:Enabled"] = "true";
        builder.Configuration["Metrics:Endpoint"] = endpoint;
        var error = Assert.Throws<InvalidOperationException>(() => builder.AddWorkbenchMetrics());
        Assert.DoesNotContain("sentinel", error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public async Task Export_is_metrics_only_with_fixed_resource_and_headers()
    {
        const string service = "memory-workbench-api";
        var transport = new CaptureTransport();
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Metrics:Enabled"] = "true",
            ["Metrics:Endpoint"] = "http://127.0.0.1:14318/v1/metrics",
            ["OTEL_RESOURCE_ATTRIBUTES"] = "private=sentinel-resource",
            ["OTEL_EXPORTER_OTLP_HEADERS"] = "private=sentinel-header",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:1"
        });
        builder.AddWorkbenchMetrics();
        // Aspire integrations may merge their own meter subscriptions into this provider.
        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter("Npgsql"));
        builder.Services.AddHttpClient("OtlpMetricExporter").ConfigurePrimaryHttpMessageHandler(() => transport);
        using var host = builder.Build();
        await host.StartAsync();
        var provider = host.Services.GetRequiredService<MeterProvider>();
        var resource = provider.GetResource().Attributes.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal(service, Assert.Single(resource).Value);
        Assert.Equal("service.name", Assert.Single(resource).Key);
        var metrics = host.Services.GetRequiredService<WorkbenchMetrics>();
        using var activity = new System.Diagnostics.Activity("sentinel-private-activity").SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C).Start();
        metrics.RecordMaintenance(MaintenanceMetricRole.Curator, MaintenanceOutcome.Returned, System.Diagnostics.Stopwatch.GetTimestamp());
        var factory = host.Services.GetRequiredService<IMeterFactory>();
        factory.Create(WorkbenchMetrics.MeterName).CreateCounter<long>("mwb.http.requests").Add(1,
            new KeyValuePair<string, object?>("operation", "other"),
            new KeyValuePair<string, object?>("result", "success"),
            new KeyValuePair<string, object?>("private", "sentinel-private-extra-tag"));
        using var foreign = new Meter("Npgsql");
        foreign.CreateCounter<long>("sentinel-private-counter").Add(1, new KeyValuePair<string, object?>("private", "sentinel-private-tag"));
        Assert.True(provider.ForceFlush(5_000));
        var request = Assert.Single(transport.Requests);
        Assert.Equal("http://127.0.0.1:14318/v1/metrics", request.Uri);
        Assert.Empty(request.Headers);
        var payload = Encoding.UTF8.GetString(request.Body);
        Assert.Contains(service, payload);
        Assert.Contains("mwb.maintenance.attempts", payload);
        Assert.DoesNotContain("sentinel", payload);
        Assert.DoesNotContain("service.instance.id", payload);
        Assert.Equal(-1, request.Body.AsSpan().IndexOf(Convert.FromHexString(activity.TraceId.ToHexString())));
        await host.StopAsync();
    }

    private sealed class CaptureTransport : HttpMessageHandler
    {
        public List<(string Uri, string[] Headers, byte[] Body)> Requests { get; } = [];
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Where(h => h.Key != "User-Agent").Select(h => h.Key).ToArray(), request.Content!.ReadAsByteArrayAsync(token).GetAwaiter().GetResult()));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(Send(request, token));
    }
}

internal sealed class MetricCapture : IDisposable
{
    private readonly MeterListener listener = new();
    public ConcurrentQueue<(string Name, string? Unit, double Value, Dictionary<string, string> Tags)> Values { get; } = new();
    public MetricCapture(IMeterFactory factory)
    {
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == WorkbenchMetrics.MeterName && ReferenceEquals(instrument.Meter.Scope, factory))
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((i, v, t, _) => Record(i, v, t));
        listener.SetMeasurementEventCallback<double>((i, v, t, _) => Record(i, v, t));
        listener.Start();
    }
    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
        Values.Enqueue((instrument.Name, instrument.Unit, value, tags.ToArray().ToDictionary(p => p.Key, p => p.Value!.ToString()!)));
    public void Dispose() => listener.Dispose();
}
