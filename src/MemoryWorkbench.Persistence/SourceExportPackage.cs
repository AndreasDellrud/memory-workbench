using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Persistence;

public sealed record SourceArchiveMetadata(
    string Id,
    string Sha256,
    string FileName,
    string ContentType,
    long OriginalLength,
    DateTimeOffset ArchivedAtUtc);

public sealed record SourceExportManifest(
    string Format,
    SourceArchiveMetadata Archive,
    IngestionRecord Ingestion,
    IReadOnlyList<KnowledgeCandidate> Candidates,
    IReadOnlyList<ReviewHistory> ReviewHistory);

public sealed record SourceExportPackage(string FileName, byte[] Bytes)
{
    public const string Format = "memory-workbench-source-export-v1";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static SourceExportPackage Create(
        SourceArchive archive,
        IngestionRecord ingestion,
        IReadOnlyList<KnowledgeCandidate> candidates,
        IReadOnlyList<ReviewHistory> reviewHistory)
    {
        var manifest = new SourceExportManifest(
            Format,
            new SourceArchiveMetadata(
                archive.Id,
                archive.Sha256,
                archive.FileName,
                archive.ContentType,
                archive.OriginalBytes.LongLength,
                archive.ArchivedAtUtc),
            ingestion,
            candidates,
            reviewHistory);

        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var originalEntry = zip.CreateEntry("original.bin", CompressionLevel.NoCompression);
            using (var originalStream = originalEntry.Open())
            {
                originalStream.Write(archive.OriginalBytes);
            }

            var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using var manifestStream = manifestEntry.Open();
            JsonSerializer.Serialize(manifestStream, manifest, JsonOptions);
        }

        return new SourceExportPackage($"memory-workbench-source-{archive.Id}.zip", output.ToArray());
    }
}

public sealed class SourceCatalogueIncompleteException(string archiveId)
    : Exception($"Source '{archiveId}' has an incomplete archive or ingestion record.");

public sealed class SourceExportNotTerminalException(string archiveId, IngestionStatus status)
    : Exception($"Source '{archiveId}' cannot be exported while its ingestion status is '{status}'.");
