using System.Diagnostics.Metrics;
using OpenTelemetry.Metrics;

namespace GroupSplit.ServiceDefaults;

/// <summary>Small production metric set for request health and process resource trends.</summary>
public static class EssentialMetrics
{
    public static MetricStreamConfiguration Select(Instrument instrument)
        => instrument.Name switch
        {
            "http.server.request.duration" => new MetricStreamConfiguration
            {
                TagKeys = ["http.request.method", "http.response.status_code", "http.route", "error.type"]
            },
            "http.client.request.duration" => new MetricStreamConfiguration
            {
                TagKeys = ["http.request.method", "http.response.status_code", "server.address", "error.type"]
            },
            // What each paid model call used, by input or output and by model. The one figure an
            // operator needs to see what transcription costs.
            "gen_ai.client.token.usage" => new MetricStreamConfiguration
            {
                TagKeys = ["gen_ai.token.type", "gen_ai.request.model", "gen_ai.operation.name"]
            },
            "dotnet.process.cpu.time" => new MetricStreamConfiguration { TagKeys = ["cpu.mode"] },
            "dotnet.process.memory.working_set" => new MetricStreamConfiguration { TagKeys = [] },
            "dotnet.gc.collections" or "dotnet.gc.last_collection.heap.size" =>
                new MetricStreamConfiguration { TagKeys = ["gc.heap.generation"] },
            _ => MetricStreamConfiguration.Drop
        };
}
