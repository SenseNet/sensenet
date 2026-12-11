#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SenseNet.Configuration;
using SenseNet.ContentRepository.Search.Indexing.Integrity;
using SenseNet.ContentRepository.Storage.Data;
using SenseNet.Search.Indexing;
using SenseNet.Search.Indexing.Integrity;
using Task = System.Threading.Tasks.Task;

namespace SenseNet.ODataTests;

[TestClass]
public class IndexIntegrityCheckServiceTests : ODataTestBase
{
    [TestMethod]
    public Task IndexIntegrity_ChecksCapacityDuringAnExportWithOnlyStructuralIssues() => ODataTestAsync(async () =>
    {
        var scratch = Directory.CreateTempSubdirectory("sensenet-integrity-");
        try
        {
            var engine = new TestIndex(5000, (_, issue) =>
            {
                for (var id = 0; id < 5000; id++)
                    issue(new(DifferenceKind.MissingField, DocId: id, Field: "VersionId"));
            });
            var service = new IndexIntegrityCheckService(Providers.Instance.IndexManager, TimeProvider.System);
            var issuesPath = Path.Combine(scratch.FullName, "issues.jsonl");
            var error = await Assert.ThrowsExceptionAsync<IOException>(() => service.CheckAsync(new TestDataSource(),
                engine, new(scratch.FullName, () =>
                {
                    if (File.Exists(issuesPath) && new FileInfo(issuesPath).Length > 1024)
                        throw new IOException("Storage limit reached.");
                }), _ => Assert.Fail("The comparison must not start after the storage limit is reached."),
                CancellationToken.None));

            Assert.AreEqual("Storage limit reached.", error.Message);
            Assert.AreEqual(4096, File.ReadLines(issuesPath).Count());
        }
        finally { scratch.Delete(recursive: true); }
    });

    [TestMethod]
    public Task IndexIntegrity_ResolvesPathsAcrossDatabaseAndIndexSnapshots() => ODataTestAsync(async () =>
    {
        var scratch = Directory.CreateTempSubdirectory("sensenet-integrity-");
        try
        {
            var source = new TestDataSource(
                new DatabaseVersion(2, 1, 21, 1, 2, 2) { Path = "/Root/árvíz" },
                new DatabaseVersion(3, 1, 22, 1, 3, 3) { Path = "/Root/Current" });
            var engine = new TestIndex(3, (write, issue) =>
            {
                write(new SavedIndexVersion(1, 0, default) { Path = "/Root/Orphan" });
                var match = new SavedIndexVersion(3, 1, new IndexMetadata
                    { Present = Fields.VersionTimestamp, VersionTimestamp = 2 }) { Path = "/Root/Old" };
                write(match);
                issue(new(DifferenceKind.MissingField, 3, 1, Field: "Id") { Index = match });
                issue(new(DifferenceKind.MissingField, DocId: 2, Field: "VersionId")
                    { Index = new SavedIndexVersion(0, 2, default) { Path = "/Root/NoVersion" } });
            });
            var service = new IndexIntegrityCheckService(Providers.Instance.IndexManager, TimeProvider.System);
            var differences = new List<Difference>();
            await service.CheckAsync(source, engine, new(scratch.FullName, () => { }),
                differences.Add, CancellationToken.None);

            var structuralIssue = differences.Single(row => row.Field == "Id");
            Assert.AreEqual("/Root/Old", structuralIssue.Index?.Path);
            Assert.AreEqual("/Root/Current", structuralIssue.Path);
            Assert.AreEqual("/Root/Current", differences.Single(row => row.Kind == DifferenceKind.DifferentVersionTimestamp).Path);
            Assert.AreEqual("/Root/NoVersion", differences.Single(row => row.Field == "VersionId").Path);
            Assert.AreEqual("/Root/Orphan", differences.Single(row => row.Kind == DifferenceKind.NotInDatabase).Path);
            Assert.AreEqual("/Root/árvíz", differences.Single(row => row.Kind == DifferenceKind.NotInIndex).Path);
        }
        finally { scratch.Delete(recursive: true); }
    });

    private sealed class TestDataSource(params DatabaseVersion[] rows) : IIndexIntegrityDataSource
    {
        public string IntegrityDatabaseIdentity => "check-test";

        public System.Threading.Tasks.Task<int> ExportIntegrityVersionsAsync(IReadOnlySet<int> excludedNodeTypes,
            Action snapshotOpened, Action<DatabaseVersion> write, CancellationToken cancellationToken)
        {
            snapshotOpened();
            foreach (var row in rows)
                write(row);
            return Task.FromResult(0);
        }

        public System.Threading.Tasks.Task<IReadOnlyList<DatabaseVersion>> ReadIntegrityVersionsAsync(
            IReadOnlyCollection<int> versionIds, IReadOnlySet<int> excludedNodeTypes, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class TestIndex(int maxDoc, Action<Action<SavedIndexVersion>, Action<Difference>> export)
        : IIndexIntegrityEngine, IIndexIntegrityReader
    {
        public string IndexIdentity => "check-test";
        public long CommitVersion => 1;
        public IndexingActivityStatus Activity => new();
        public int MaxDoc => maxDoc;
        public int ContentDocuments => MaxDoc;

        public IIndexIntegrityReader OpenIntegrityReader(CancellationToken cancellationToken) => this;

        public void Export(string scratchPath, Action<SavedIndexVersion> write, Action<Difference> issue,
            CancellationToken cancellationToken) => export(write, issue);

        public IndexIntegrityProbe ProbeIntegrity(IReadOnlyCollection<int> versionIds, string scratchPath,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public bool TryApplyIntegrityRepairs(long revision, IReadOnlyList<IndexIntegrityUpdate> updates,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Dispose() { }
    }
}
