#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using STT = System.Threading.Tasks;
using SenseNet.Search.Indexing.Integrity;

namespace SenseNet.ContentRepository.Search.Indexing.Integrity;

/// <summary>Replaceable source of index integrity reports and targeted repairs.</summary>
public interface IIndexIntegrityProvider
{
    string ProviderId { get; }
    int RepairFormatVersion { get; }
    IndexIntegrityCapabilities GetCapabilities();

    Task<IndexIntegrityCheckResult> CheckAsync(IndexIntegrityWork work, Action<Difference> report,
        CancellationToken cancellationToken);
    STT.Task RepairAsync(IndexIntegrityWork work, IReadOnlyList<IndexIntegritySelection> selection,
        Action<IndexIntegrityRepairItem> report, CancellationToken cancellationToken);
}

internal interface IIndexIntegrityVersionRepairProvider
{
    Task<IReadOnlyDictionary<int, string>> RepairVersionsAsync(IndexIntegrityWork work,
        IReadOnlyCollection<int> versionIds, CancellationToken cancellationToken);
}

public sealed record IndexIntegrityCapabilities(bool CanCheck, bool CanRepair, string SourceId)
{
    /// <summary>Indicates whether the configured index is currently running.</summary>
    public bool IsIndexRunning { get; init; }
}

public sealed record IndexIntegrityWork(string ScratchDirectory, Action CheckCapacity);
public sealed record IndexIntegrityPhase(DateTimeOffset StartedAtUtc, DateTimeOffset FinishedAtUtc,
    long DurationMs, DateTimeOffset? CapturedAtUtc = null);
public sealed record IndexIntegrityCheckResult(CheckCounts Counts, long DifferentDocuments,
    int DatabaseLastActivityId, long IndexCommitVersion, int IndexLastActivityId, int[] IndexGaps,
    IndexIntegrityPhase DatabaseExport, IndexIntegrityPhase IndexExport, IndexIntegrityPhase Comparison);

public sealed record IndexIntegritySelection(long DifferenceId, DifferenceKind Kind, int? VersionId,
    string? Field, bool RepairableByVersionId)
{
    internal int? RepairVersionId => RepairableByVersionId && VersionId is > 0 ? VersionId : null;
}

public sealed record IndexIntegrityRepairItem(long DifferenceId, int? VersionId, string Status);
