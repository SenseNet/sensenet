#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SenseNet.ContentRepository.Storage.Data;
using SenseNet.Search;
using SenseNet.Search.Indexing;
using SenseNet.Search.Indexing.Integrity;

namespace SenseNet.ContentRepository.Search.Indexing.Integrity;

internal sealed class IndexIntegrityRepairService(IDataStore dataStore)
{
    internal const int BatchSize = 128;

    public async Task<IReadOnlyDictionary<int, string>> RepairAsync(IndexManager indexManager, IIndexIntegrityWriter writer,
        IReadOnlyCollection<int> versionIds, CancellationToken cancel)
    {
        var rows = (await dataStore.LoadIndexDocumentsAsync(versionIds, cancel).ConfigureAwait(false))
            .ToDictionary(row => row.VersionId);
        var excluded = indexManager.GetNotIndexedNodeTypes().ToHashSet();
        var updates = new List<IndexIntegrityUpdate>(versionIds.Count);
        var results = new Dictionary<int, string>(versionIds.Count);
        foreach (var id in versionIds)
        {
            cancel.ThrowIfCancellationRequested();
            if (!rows.TryGetValue(id, out var row) || excluded.Contains(row.NodeTypeId))
            {
                updates.Add(new(id, null));
                results.Add(id, "repaired");
                continue;
            }

            var document = CompleteDocument(indexManager, row);
            if (document == null)
            {
                results.Add(id, "invalid_source_document");
                continue;
            }

            updates.Add(new(id, document));
            results.Add(id, "repaired");
        }

        if (updates.Count > 0)
            writer.ApplyIntegrityRepairs(updates, cancel);
        return results;
    }

    private static IndexDocument? CompleteDocument(IndexManager indexManager, IndexDocumentData row)
    {
        try
        {
            var document = indexManager.CompleteIndexDocument(row);
            return document != null && HasIntegerField(document, IndexFieldName.VersionId, row.VersionId) &&
                HasIntegerField(document, IndexFieldName.NodeId, row.NodeId) ? document : null;
        }
        catch (Exception error) when (error is SerializationException or FormatException or ArgumentException
            or InvalidOperationException or InvalidDataException or Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    private static bool HasIntegerField(IndexDocument document, string name, int value) =>
        document.Fields.TryGetValue(name, out var field) && field.Type == IndexValueType.Int &&
        field.Mode != IndexingMode.No && field.IntegerValue == value;

    internal static IndexIntegrityRepairItem GetResult(IndexIntegritySelection item, Dictionary<int, string> results)
    {
        if (item.RepairVersionId is not int id)
            return new(item.DifferenceId, item.VersionId, "manual_review_required");

        var status = results[id];
        if (status == "repaired")
            results[id] = "already_repaired";
        return new(item.DifferenceId, id, status);
    }
}
