#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;
using SenseNet.ContentRepository.Search.Indexing.Integrity;
using SenseNet.Search.Indexing.Integrity;

namespace SenseNet.OData.Operations.IndexIntegrity;

internal sealed class IndexIntegrityReportWriter : IDisposable
{
    private const int CsvSchemaVersion = 4;
    private const int LegacyCsvSchemaVersion = 3;
    private const int ChunkSize = 4096;
    private const int MergeFanIn = 64;
    private static readonly string[] Columns =
    [
        "differenceId", "kind", "versionId", "nodeId", "field", "expected", "actual", "repairableByVersionId",
        "nodeModificationDateUtc", "versionModificationDateUtc", "sqlNodeTimestamp", "sqlVersionTimestamp",
        "indexNodeTimestamp", "indexVersionTimestamp", "path"
    ];
    private static readonly string[] LegacyCsvColumns = Columns[..^1];
    private static readonly char[] CharactersRequiringQuotes = [',', '"', '\r', '\n'];
    private static readonly Comparer<string> PathComparer = Comparer<string>.Create((left, right) =>
    {
        var emptyOrder = string.IsNullOrEmpty(left).CompareTo(string.IsNullOrEmpty(right));
        return emptyOrder != 0 ? emptyOrder : StringComparer.OrdinalIgnoreCase.Compare(left, right);
    });
    private static readonly Comparer<(string Path, int Chunk)> MergeOrder =
        Comparer<(string Path, int Chunk)>.Create((left, right) =>
        {
            var order = PathComparer.Compare(left.Path, right.Path);
            return order != 0 ? order : left.Chunk.CompareTo(right.Chunk);
        });

    private readonly string _reportPath;
    private readonly StreamWriter _writer;
    private readonly FileStream _stream;
    private readonly Action _checkCapacity;
    private readonly Dictionary<DifferenceKind, long> _counts = new();
    private readonly List<ReportRow> _rows = new(ChunkSize);
    private readonly List<string> _chunks = new();
    private long _differences;
    private int _nextChunk;

    public IndexIntegrityReportWriter(string path, Action checkCapacity)
    {
        _reportPath = path;
        _stream = File.Create(path);
        _writer = new StreamWriter(_stream, leaveOpen: true) { NewLine = "\r\n" };
        _writer.WriteLine(string.Join(',', Columns));
        _checkCapacity = checkCapacity;
    }

    public void Write(Difference difference)
    {
        var database = difference.Database;
        var index = difference.Index;
        var id = difference.VersionId ?? index?.VersionId;
        var metadata = index?.Metadata;
        var path = difference.Path ?? string.Empty;
        _counts[difference.Kind] = _counts.GetValueOrDefault(difference.Kind) + 1;
        _differences++;
        _rows.Add(new(path, FormatRow(
            difference.Kind,
            id is > 0 ? id : null,
            difference.NodeId ?? database?.NodeId,
            difference.Field,
            difference.Expected,
            difference.Actual,
            id is > 0 && metadata?.AmbiguousVersionId != true &&
                difference.Field != "VersionId",
            database?.NodeModificationDateUtc,
            database?.VersionModificationDateUtc,
            database?.NodeTimestamp,
            database?.VersionTimestamp,
            metadata is { } im && (im.Present & Fields.NodeTimestamp) != 0 ? im.NodeTimestamp : (long?)null,
            metadata is { } vm && (vm.Present & Fields.VersionTimestamp) != 0 ? vm.VersionTimestamp : (long?)null,
            path)));
        if (_rows.Count == ChunkSize)
            FlushChunk();
    }

    public void CompleteReport(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        long id = 0;
        foreach (var row in ReadSortedRows(cancel))
        {
            cancel.ThrowIfCancellationRequested();
            _writer.Write((++id).ToString(CultureInfo.InvariantCulture));
            _writer.Write(',');
            _writer.WriteLine(row.Csv);
            if (id % ChunkSize == 0)
            {
                _writer.Flush();
                _checkCapacity();
            }
        }
        _writer.Flush();
        _stream.Flush(flushToDisk: true);
        _checkCapacity();
    }

    private IEnumerable<ReportRow> ReadSortedRows(CancellationToken cancel)
    {
        if (_chunks.Count == 0)
            return _rows.OrderBy(row => row.Path, PathComparer);
        if (_rows.Count > 0)
            FlushChunk();

        var chunks = _chunks.ToArray();
        // Keep the number of open files bounded even when the report spans many chunks.
        while (chunks.Length > MergeFanIn)
            chunks = chunks.Chunk(MergeFanIn).Select(group => WriteChunk(MergeChunks(group, cancel))).ToArray();
        return MergeChunks(chunks, cancel);
    }

    private void FlushChunk()
    {
        _chunks.Add(WriteChunk(_rows.OrderBy(row => row.Path, PathComparer)));
        _rows.Clear();
    }

    private string WriteChunk(IEnumerable<ReportRow> rows)
    {
        var path = _reportPath + "." + (++_nextChunk).ToString(CultureInfo.InvariantCulture);
        using (var writer = new BinaryWriter(File.Create(path)))
        {
            var written = 0;
            foreach (var row in rows)
            {
                writer.Write(row.Path);
                writer.Write(row.Csv);
                if (++written % ChunkSize == 0)
                {
                    writer.Flush();
                    _checkCapacity();
                }
            }
        }
        _checkCapacity();
        return path;
    }

    private static IEnumerable<ReportRow> MergeChunks(string[] chunks, CancellationToken cancel)
    {
        var readers = new BinaryReader?[chunks.Length];
        var queue = new PriorityQueue<ReportRow, (string Path, int Chunk)>(MergeOrder);

        void EnqueueNext(int chunk)
        {
            var reader = readers[chunk]!;
            if (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                var row = new ReportRow(reader.ReadString(), reader.ReadString());
                queue.Enqueue(row, (row.Path, chunk));
                return;
            }
            reader.Dispose();
            readers[chunk] = null;
            File.Delete(chunks[chunk]);
        }

        try
        {
            for (var chunk = 0; chunk < chunks.Length; chunk++)
            {
                cancel.ThrowIfCancellationRequested();
                readers[chunk] = new BinaryReader(File.OpenRead(chunks[chunk]));
                EnqueueNext(chunk);
            }
            while (queue.TryDequeue(out var row, out var key))
            {
                cancel.ThrowIfCancellationRequested();
                yield return row;
                EnqueueNext(key.Chunk);
            }
        }
        finally
        {
            foreach (var reader in readers)
                reader?.Dispose();
        }
    }

    private readonly record struct ReportRow(string Path, string Csv);

    public JsonElement Finish(IndexIntegrityCheckResult result, IntegrityRun run, string summaryPath)
    {
        var summary = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = CsvSchemaVersion,
            status = _differences == 0 ? "consistent" : "differences",
            run.ProviderId,
            run.RepairFormatVersion,
            result.Counts.DatabaseVersions,
            result.Counts.IndexDocuments,
            result.Counts.MatchedDocuments,
            differences = _differences,
            result.DifferentDocuments,
            countsByKind = _counts,
            run.StartedAtUtc,
            run.FinishedAtUtc,
            run.DurationMs,
            phases = new { result.DatabaseExport, result.IndexExport, result.Comparison },
            lastActivity = new
            {
                database = result.DatabaseLastActivityId,
                index = new
                {
                    commitVersion = result.IndexCommitVersion.ToString(CultureInfo.InvariantCulture),
                    lastActivityId = result.IndexLastActivityId,
                    gaps = result.IndexGaps
                }
            },
            sourceSnapshotsIndependent = true
        }, IndexIntegrityFileStore.Json);
        using (var summaryStream = File.Create(summaryPath))
        {
            JsonSerializer.Serialize(summaryStream, summary, IndexIntegrityFileStore.Json);
            summaryStream.Flush(flushToDisk: true);
        }
        _checkCapacity();
        return summary;
    }

    private static string FormatRow(params object?[] values)
    {
        var row = new StringBuilder();
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
                row.Append(',');
            var cell = FormatCell(values[i]);
            if (cell == null)
                continue;
            if (cell.IndexOfAny(CharactersRequiringQuotes) < 0)
            {
                row.Append(cell);
                continue;
            }
            row.Append('"').Append(cell.Replace("\"", "\"\"")).Append('"');
        }
        return row.ToString();
    }

    private static string? FormatCell(object? value) => value switch
    {
        null => null,
        string text => text,
        bool flag => flag ? "true" : "false",
        DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
        JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement element => element.GetRawText(),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => JsonSerializer.Serialize(value, IndexIntegrityFileStore.Json)
    };

    public void Dispose()
    {
        _writer.Dispose();
        _stream.Dispose();
    }

    public static async Task<long> ValidateSelectionAsync(FileStream stream,
        IntegrityRun check, IntegritySelectionRequest request, CancellationToken cancel,
        Action<IndexIntegritySelection>? collect = null)
    {
        if (stream.Length != check.ReportLength)
            throw new InvalidDataException("The integrity report length does not match the saved report length.");
        stream.Position = 0;

        long selectedCount = 0;
        await foreach (var item in ReadSelectionAsync(stream, check, request, cancel).ConfigureAwait(false))
        {
            selectedCount++;
            collect?.Invoke(item);
        }
        if (!request.SelectsAll && (selectedCount == 0 ||
            request.DifferenceIds is { } ids && ids.LongLength != selectedCount))
            throw new InvalidIntegritySelectionException();

        stream.Position = 0;
        return selectedCount;
    }

    public static async IAsyncEnumerable<IndexIntegritySelection> ReadSelectionAsync(FileStream stream,
        IntegrityRun check, IntegritySelectionRequest request, [EnumeratorCancellation] CancellationToken cancel)
    {
        var ids = request.DifferenceIds;
        var kinds = request.Kinds;
        using var reader = new StreamReader(stream, leaveOpen: true);
        var summary = check.Summary ?? throw new InvalidDataException("The integrity report has no summary.");
        var differenceCount = summary.GetProperty("differences").GetInt64();
        var schemaVersion = summary.GetProperty("schemaVersion").GetInt32();
        if (schemaVersion is not (1 or 2 or LegacyCsvSchemaVersion or CsvSchemaVersion))
            throw new InvalidDataException("Unsupported integrity report schema version.");
        var columns = schemaVersion == LegacyCsvSchemaVersion ? LegacyCsvColumns : Columns;
        using var csv = schemaVersion >= LegacyCsvSchemaVersion
            ? new TextFieldParser(reader) { TrimWhiteSpace = false } : null;
        if (csv != null)
        {
            csv.SetDelimiters(",");
            if (ReadCsvFields(csv) is not { } header || !header.SequenceEqual(columns))
                throw new InvalidDataException("Invalid integrity report CSV header.");
        }
        var hasInlineSummary = schemaVersion == 1;
        for (long expectedId = 1; expectedId <= differenceCount; expectedId++)
        {
            cancel.ThrowIfCancellationRequested();
            var difference = csv != null ? ReadCsvDifference(csv, columns.Length)
                : await ReadJsonDifferenceAsync(reader, hasInlineSummary, cancel).ConfigureAwait(false);
            if (difference.DifferenceId != expectedId)
                throw new InvalidDataException("Invalid integrity difference record.");
            // The controller supplies sorted, distinct difference IDs.
            if (request.SelectsAll || ids != null && Array.BinarySearch(ids, difference.DifferenceId) >= 0 ||
                kinds != null && kinds.Contains(difference.Kind))
                yield return difference;
        }
        if (hasInlineSummary)
        {
            var line = await reader.ReadLineAsync(cancel).ConfigureAwait(false)
                ?? throw new InvalidDataException("The integrity report has no summary.");
            using var record = JsonDocument.Parse(line);
            var row = record.RootElement;
            if (row.GetProperty("type").GetString() != "summary" || row.GetProperty("differences").GetInt64() != differenceCount)
                throw new InvalidDataException("The integrity report summary does not match its records.");
        }
        if (csv != null ? !csv.EndOfData : await reader.ReadLineAsync(cancel).ConfigureAwait(false) != null)
            throw new InvalidDataException("The integrity report contains unexpected records.");
    }

    private static IndexIntegritySelection ReadCsvDifference(TextFieldParser csv, int columnCount)
    {
        var row = ReadCsvFields(csv)
            ?? throw new InvalidDataException("The integrity report has fewer differences than its summary.");
        if (row.Length != columnCount ||
            !long.TryParse(row[0], NumberStyles.None, CultureInfo.InvariantCulture, out var differenceId) ||
            !Enum.TryParse<DifferenceKind>(row[1], out var kind) || Enum.GetName(kind) != row[1] ||
            !bool.TryParse(row[7], out var repairable))
            throw new InvalidDataException("Invalid integrity difference record.");

        int? versionId = null;
        if (row[2].Length != 0)
        {
            if (!int.TryParse(row[2], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                throw new InvalidDataException("Invalid integrity difference version ID.");
            versionId = id;
        }
        return new(differenceId, kind, versionId, row[4].Length == 0 ? null : row[4], repairable);
    }

    private static string[]? ReadCsvFields(TextFieldParser csv)
    {
        try { return csv.ReadFields(); }
        catch (MalformedLineException error)
        {
            throw new InvalidDataException("Invalid integrity report CSV record.", error);
        }
    }

    private static async Task<IndexIntegritySelection> ReadJsonDifferenceAsync(StreamReader reader,
        bool hasInlineSummary, CancellationToken cancel)
    {
        var line = await reader.ReadLineAsync(cancel).ConfigureAwait(false)
            ?? throw new InvalidDataException("The integrity report has fewer differences than its summary.");
        using var record = JsonDocument.Parse(line);
        var row = record.RootElement;
        var difference = row.Deserialize<IndexIntegritySelection>(IndexIntegrityFileStore.Json);
        if (difference == null || hasInlineSummary && row.GetProperty("type").GetString() != "difference")
            throw new InvalidDataException("Invalid integrity difference record.");
        return difference;
    }
}

internal sealed record IntegritySelectionRequest(long[]? DifferenceIds, DifferenceKind[]? Kinds)
{
    internal static IntegritySelectionRequest All { get; } = new(null, null);
    internal bool SelectsAll => DifferenceIds == null && Kinds == null;
}

internal sealed class InvalidIntegritySelectionException : Exception;
