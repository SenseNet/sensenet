#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using STT = System.Threading.Tasks;
using SenseNet.ContentRepository.Storage.Data;
using SenseNet.ContentRepository.Storage.Security;
using SenseNet.Search.Indexing.Integrity;

namespace SenseNet.ContentRepository.Search.Indexing.Integrity;

internal sealed class DefaultIndexIntegrityProvider(IDataStore dataStore, IIndexManager indexManager,
    IndexIntegrityCheckService checker, IndexIntegrityRepairService repairer)
    : IIndexIntegrityProvider, IIndexIntegrityVersionRepairProvider
{
    public string ProviderId => "sensenet.mssql.lucene29-local";
    public int RepairFormatVersion => 1;

    public IndexIntegrityCapabilities GetCapabilities()
    {
        var isIndexRunning = indexManager.Running;
        var indexingEngine = indexManager.IndexingEngine;
        if (dataStore.DataProvider is not IIndexIntegrityDataSource dataSource ||
            indexingEngine is not IIndexIntegrityEngine engine || indexingEngine.IndexIsCentralized)
            return new(false, false, string.Empty) { IsIndexRunning = isIndexRunning };

        var source = $"{dataSource.IntegrityDatabaseIdentity}\n{engine.IndexIdentity}";
        var sourceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        return new(true, indexManager is IndexManager && engine is IIndexIntegrityWriter, sourceId)
            { IsIndexRunning = isIndexRunning };
    }

    public async Task<IndexIntegrityCheckResult> CheckAsync(IndexIntegrityWork work, Action<Difference> report,
        CancellationToken cancellationToken)
    {
        using var account = new SystemAccount();
        return await checker.CheckAsync((IIndexIntegrityDataSource)dataStore.DataProvider,
            (IIndexIntegrityEngine)indexManager.IndexingEngine, work, report, cancellationToken).ConfigureAwait(false);
    }

    public async STT.Task RepairAsync(IndexIntegrityWork work, IReadOnlyList<IndexIntegritySelection> selection,
        Action<IndexIntegrityRepairItem> report, CancellationToken cancellationToken)
    {
        if (!GetCapabilities().CanRepair)
            throw new NotSupportedException("The current index engine does not support integrity repair.");

        var ids = selection.Select(item => item.RepairVersionId).OfType<int>().ToHashSet();
        var results = new Dictionary<int, string>();
        foreach (var batch in ids.Chunk(IndexIntegrityRepairService.BatchSize))
        {
            var batchResults = await RepairVersionsAsync(work, batch, cancellationToken).ConfigureAwait(false);
            foreach (var result in batchResults)
                results.Add(result.Key, result.Value);
        }

        foreach (var item in selection)
            report(IndexIntegrityRepairService.GetResult(item, results));
    }

    public async Task<IReadOnlyDictionary<int, string>> RepairVersionsAsync(IndexIntegrityWork work,
        IReadOnlyCollection<int> versionIds, CancellationToken cancellationToken)
    {
        using var account = new SystemAccount();
        work.CheckCapacity();
        return await repairer.RepairAsync((IndexManager)indexManager, (IIndexIntegrityWriter)indexManager.IndexingEngine,
            versionIds, cancellationToken).ConfigureAwait(false);
    }
}
