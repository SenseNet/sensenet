#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace SenseNet.Search.Indexing.Integrity;

/// <summary>Optional operations on a running index engine.</summary>
public interface IIndexIntegrityEngine
{
    string IndexIdentity { get; }
    IIndexIntegrityReader OpenIntegrityReader(CancellationToken cancellationToken);
    IndexIntegrityProbe ProbeIntegrity(IReadOnlyCollection<int> versionIds, string scratchPath,
        CancellationToken cancellationToken);
    bool TryApplyIntegrityRepairs(long revision, IReadOnlyList<IndexIntegrityUpdate> updates,
        CancellationToken cancellationToken);
}

/// <summary>Applies and commits a batch of integrity updates by VersionId.</summary>
public interface IIndexIntegrityWriter
{
    void ApplyIntegrityRepairs(IReadOnlyList<IndexIntegrityUpdate> updates, CancellationToken cancellationToken);
}

public interface IIndexIntegrityReader : IDisposable
{
    long CommitVersion { get; }
    IndexingActivityStatus Activity { get; }
    int MaxDoc { get; }
    int ContentDocuments { get; }

    /// <summary>Emits all index rows and structural issues in a single pass over the fixed reader.</summary>
    void Export(string scratchPath, Action<SavedIndexVersion> write, Action<Difference> issue,
        CancellationToken cancellationToken);

    /// <summary>Exports the index and checks capacity while writing its temporary files.</summary>
    void Export(string scratchPath, Action<SavedIndexVersion> write, Action<Difference> issue,
        Action checkCapacity, CancellationToken cancellationToken) =>
        Export(scratchPath, write, issue, cancellationToken);
}

public sealed record IndexIntegrityProbe(long Revision, IReadOnlyList<SavedIndexVersion> Documents,
    IReadOnlyList<Difference> Issues);

/// <summary>A null document requests deletion of all copies of the indicated version.</summary>
public sealed record IndexIntegrityUpdate(int VersionId, IndexDocument? Document);
