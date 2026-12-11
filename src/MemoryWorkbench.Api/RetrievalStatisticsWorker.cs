using System.Threading.Channels;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api;

public sealed class RetrievalStatisticsWorker(
    RetrievalStatisticsWriter writer,
    ILogger<RetrievalStatisticsWorker> logger) : BackgroundService
{
    private sealed record Read(string Scope, bool Abstained, string[] MemoryIds, RetrievalChannel Channel,
        DateTimeOffset AtUtc, RetrievalMeasurement Measurement);

    private readonly Channel<Read> _reads = Channel.CreateBounded<Read>(new BoundedChannelOptions(256)
    {
        SingleReader = true
    });

    public void Enqueue(ProjectKnowledgeContext context, RetrievalChannel channel, RetrievalMeasurement measurement)
    {
        var read = new Read(context.Project, context.Abstained,
            context.Memories.Select(memory => memory.Id).ToArray(), channel, DateTimeOffset.UtcNow, measurement);
        if (!_reads.Writer.TryWrite(read))
            logger.LogWarning("Retrieval statistics queue is full or closed. A context read was not recorded.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var read in _reads.Reader.ReadAllAsync(stoppingToken))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await writer.RecordAsync(read.Scope, read.Abstained, read.MemoryIds, read.Channel, read.AtUtc, timeout.Token, read.Measurement);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not record retrieval statistics.");
            }
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _reads.Writer.TryComplete();
        return base.StopAsync(cancellationToken);
    }
}
