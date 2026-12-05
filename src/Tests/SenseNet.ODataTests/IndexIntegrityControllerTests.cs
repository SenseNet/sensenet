#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualBasic.FileIO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SenseNet.Configuration;
using SenseNet.ContentRepository;
using SenseNet.ContentRepository.InMemory;
using SenseNet.ContentRepository.Search.Indexing;
using SenseNet.ContentRepository.Search.Indexing.Integrity;
using SenseNet.ContentRepository.Storage.Data;
using SenseNet.Extensions.DependencyInjection;
using SenseNet.OData;
using SenseNet.OData.Operations;
using SenseNet.OData.Operations.IndexIntegrity;
using SenseNet.Search;
using SenseNet.Search.Indexing;
using SenseNet.Search.Indexing.Integrity;
using Task = System.Threading.Tasks.Task;
using IoFile = System.IO.File;

namespace SenseNet.ODataTests;

[TestClass]
public class IndexIntegrityControllerTests : ODataTestBase
{
    private const string Route = "/OData.svc/('Root')/IndexIntegrity/";
    private const string CsvHeader = "differenceId,kind,versionId,nodeId,field,expected,actual,repairableByVersionId," +
        "nodeModificationDateUtc,versionModificationDateUtc,sqlNodeTimestamp,sqlVersionTimestamp," +
        "indexNodeTimestamp,indexVersionTimestamp";
    private const string InvalidFieldValue = "hibás, \"érték\"\r\nmásodik sor";

    [TestMethod]
    public void IndexIntegrity_IsOptIn()
    {
        var services = new ServiceCollection();
        services.AddSenseNetIndexIntegrityChecker<FakeProvider>(new ConfigurationBuilder().Build());
        using var container = services.BuildServiceProvider();
        Assert.IsNull(container.GetService<IIndexIntegrityProvider>());
        Assert.IsNull(container.GetService<IndexIntegrityWorker>());
        Assert.IsNull(container.GetService<IndexIntegrityController>());
    }

    [TestMethod]
    public Task IndexIntegrity_DefaultProviderRejectsRepair() => ODataTest2Async(services =>
    {
        var root = Path.Combine(Path.GetTempPath(), "sensenet-integrity-test-" + Guid.NewGuid());
        services.AddSingleton<IWebHostEnvironment>(new WebEnvironment { ContentRootPath = root });
        services.AddSenseNetIndexIntegrityChecker(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Enabled"] = "true" }).Build());
    }, async () =>
    {
        var provider = Providers.Instance.Services.GetRequiredService<IIndexIntegrityProvider>();
        Assert.IsInstanceOfType<DefaultIndexIntegrityProvider>(provider);
        await Assert.ThrowsExceptionAsync<NotSupportedException>(() =>
            provider.RepairAsync(new(string.Empty, () => { }), [], _ => { }, CancellationToken.None));

        var repair = await RequestAsync(HttpMethods.Post, Route + "Repair",
            body: $$"""{"checkId":"{{Guid.NewGuid():D}}","kinds":"All"}""");
        Assert.AreEqual(501, repair.Response.StatusCode, ResponseText(repair));
        Assert.AreEqual("unsupported_operation", Body(repair).GetProperty("error").GetString());
        Assert.AreEqual(0, (await GetRunsAsync()).Length);
    });

    [TestMethod]
    public Task IndexIntegrity_RepairsDistinctVersionsInSqlBatches()
    {
        var root = Path.Combine(Path.GetTempPath(), "sensenet-integrity-test-" + Guid.NewGuid());
        return ODataTest2Async(services =>
        {
            services.AddSingleton<IWebHostEnvironment>(new WebEnvironment { ContentRootPath = root });
            services.AddSenseNetIndexIntegrityChecker<BatchRepairProvider>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Enabled"] = "true",
                    ["MinimumFreeBytes"] = "0"
                }).Build());
        }, async () =>
        {
            var services = Providers.Instance.Services;
            var files = services.GetRequiredService<IndexIntegrityFileStore>();
            var worker = services.GetRequiredService<IndexIntegrityWorker>();
            var provider = (BatchRepairProvider)services.GetRequiredService<IIndexIntegrityProvider>();
            try
            {
                await worker.StartAsync(CancellationToken.None);
                var start = await RequestAsync(HttpMethods.Post, Route + "StartCheck", body: "{}");
                Assert.AreEqual(202, start.Response.StatusCode, ResponseText(start));
                var checkId = Body(start).GetProperty("checkId").GetGuid();
                await WaitForCompletion(files, checkId, checkId);

                var body = $$"""{"checkId":"{{checkId:D}}","kinds":"All"}""";
                var repair = await RequestAsync(HttpMethods.Post, Route + "Repair", body: body);
                Assert.AreEqual(202, repair.Response.StatusCode, ResponseText(repair));
                var repairId = Body(repair).GetProperty("repairId").GetGuid();
                await WaitForCompletion(files, checkId, repairId);

                CollectionAssert.AreEqual(new[] { 128, 1 }, provider.Reads.Select(batch => batch.Length).ToArray());
                CollectionAssert.AreEquivalent(Enumerable.Range(1, 129).ToArray(), provider.Reads.SelectMany(x => x).ToArray());
                Assert.AreEqual(2, provider.Writes.Count);
                var writes = provider.Writes.SelectMany(batch => batch).ToDictionary(item => item.VersionId);
                Assert.AreEqual(126, writes.Count);
                Assert.IsNull(writes[1].Document);
                Assert.IsNull(writes[2].Document);
                Assert.AreEqual(6, writes[6].Document!.VersionId);

                var run = files.Read(checkId, repairId)!;
                Assert.AreEqual(126, run.Summary!.Value.GetProperty("repairedVersions").GetInt32());
                var results = IoFile.ReadLines(files.RepairPath(run)).Select(line =>
                    JsonSerializer.Deserialize<IndexIntegrityRepairItem>(line, IndexIntegrityFileStore.Json)!).ToArray();
                Assert.AreEqual(131, results.Length);
                CollectionAssert.AreEqual(new[] { 3, 4, 5 }, results.Where(item => item.Status == "invalid_source_document")
                    .Select(item => item.VersionId!.Value).ToArray());
                Assert.AreEqual(new IndexIntegrityRepairItem(130, 129, "already_repaired"), results[129]);
                Assert.AreEqual(new IndexIntegrityRepairItem(131, 129, "manual_review_required"), results[130]);
                var types = await GetDifferenceTypesAsync(checkId);
                Assert.AreEqual(131L, types.Sum(type => type.GetProperty("found").GetInt64()));
                Assert.AreEqual(127L, types.Sum(type => type.GetProperty("repaired").GetInt64()));

                provider.FailRead = 4;
                var failed = await RequestAsync(HttpMethods.Post, Route + "Repair", body: body);
                Assert.AreEqual(202, failed.Response.StatusCode, ResponseText(failed));
                var failedId = Body(failed).GetProperty("repairId").GetGuid();
                await WaitForCompletion(files, checkId, failedId, expectedStatus: "failed");
                Assert.AreEqual(4, provider.Reads.Count);
                Assert.AreEqual(3, provider.Writes.Count);
                Assert.AreEqual(provider.Writes[2].Length,
                    files.Read(checkId, failedId)!.Summary!.Value.GetProperty("repairedVersions").GetInt32());
                var repairs = (await GetRunsAsync()).Single().GetProperty("repairs").EnumerateArray();
                var repairedVersionsByRun = repairs.ToDictionary(item => item.GetProperty("repairId").GetGuid(),
                    item => item.GetProperty("repairedVersions").GetInt64());
                Assert.AreEqual(126L, repairedVersionsByRun[repairId]);
                Assert.AreEqual((long)provider.Writes[2].Length, repairedVersionsByRun[failedId]);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        });
    }

    [TestMethod]
    public Task IndexIntegrity_ReportsRepairsAndRetiresPreviousCheck()
    {
        var root = Path.Combine(Path.GetTempPath(), "sensenet-integrity-test-" + Guid.NewGuid());
        return ODataTest2Async(services =>
        {
            services.AddSingleton<IWebHostEnvironment>(new WebEnvironment { ContentRootPath = root });
            services.AddSenseNetIndexIntegrityChecker<FakeProvider>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Enabled"] = "true",
                    ["MinimumFreeBytes"] = "0"
                }).Build());
        }, async () =>
        {
            var services = Providers.Instance.Services;
            var fileStore = services.GetRequiredService<IndexIntegrityFileStore>();
            var worker = services.GetRequiredService<IndexIntegrityWorker>();
            var previousUser = User.Current;
            try
            {
                await worker.StartAsync(CancellationToken.None);
                User.Current = User.Visitor;
                var anonymous = await ODataPostAsync(Route + "StartCheck", null, "{}");
                Assert.IsTrue(anonymous.StatusCode is 403 or 404, anonymous.Result);
                var anonymousRuns = await ODataGetAsync(Route + "GetRuns", null);
                Assert.IsTrue(anonymousRuns.StatusCode is 403 or 404, anonymousRuns.Result);

                User.Current = User.Administrator;
                Assert.AreEqual(0, (await GetRunsAsync()).Length);

                var cookie = await RequestAsync(HttpMethods.Post, Route + "StartCheck", body: "{}",
                    setup: request =>
                    {
                        request.Headers.Cookie = ".sn.auth=Bearer%20token";
                        request.Headers.Authorization = "Bearer token";
                    });
                Assert.AreEqual(403, cookie.Response.StatusCode);
                Assert.AreEqual("invalid_antiforgery_token", Body(cookie).GetProperty("error").GetString());

                var start = await RequestAsync(HttpMethods.Post, Route + "StartCheck", body: "{}",
                    setup: request => request.Headers["Idempotency-Key"] = "check");
                Assert.AreEqual(202, start.Response.StatusCode, ResponseText(start));
                var checkId = Body(start).GetProperty("checkId").GetGuid();
                await WaitForCompletion(fileStore, checkId, checkId);

                var retry = await RequestAsync(HttpMethods.Post, Route + "StartCheck", body: "{}",
                    setup: request => request.Headers["Idempotency-Key"] = "check");
                Assert.AreEqual(checkId, Body(retry).GetProperty("checkId").GetGuid());

                var statusQuery = $"?checkId={checkId:D}&view=status";
                var location = start.Response.Headers.Location.ToString();
                Assert.AreEqual($"/odata.svc/('Root')/IndexIntegrity/GetReport{statusQuery}", location);
                var status = await ODataGetAsync(location[..location.IndexOf('?')], statusQuery);
                Assert.AreEqual(200, status.StatusCode, status.Result);
                using var statusJson = JsonDocument.Parse(status.Result);
                Assert.AreEqual("completed", statusJson.RootElement.GetProperty("status").GetString());
                var statusSummary = statusJson.RootElement.GetProperty("summary");
                Assert.AreEqual(3L, statusSummary.GetProperty("differences").GetInt64());
                Assert.IsFalse(statusSummary.TryGetProperty("type", out _));
                var initialTypes = await GetDifferenceTypesAsync(checkId);
                CollectionAssert.AreEquivalent(new[] { "DifferentVersionTimestamp", "InvalidField", "NotInIndex" },
                    initialTypes.Select(type => type.GetProperty("kind").GetString()).ToArray());
                Assert.IsTrue(initialTypes.All(type => type.GetProperty("found").GetInt64() == 1 &&
                    type.GetProperty("repaired").GetInt64() == 0));

                var download = await RequestAsync(HttpMethods.Get, Route + "GetReport", $"?checkId={checkId:D}&$format=table");
                Assert.AreEqual(200, download.Response.StatusCode, ResponseText(download));
                Assert.AreEqual("text/csv; charset=utf-8", download.Response.ContentType);
                Assert.AreEqual(download.Response.Body.Length, download.GetODataRequest().ResponseSize);
                Assert.AreEqual("attachment; filename=\"comparison.csv\"",
                    download.Response.Headers.ContentDisposition.ToString());
                var reportPath = fileStore.ReportPath(checkId);
                Assert.AreEqual("comparison.csv", Path.GetFileName(reportPath));
                Assert.IsTrue(IoFile.Exists(reportPath));
                var csvText = ResponseText(download);
                StringAssert.StartsWith(csvText, CsvHeader + "\r\n");
                StringAssert.Contains(csvText, "\"hibás, \"\"érték\"\"\r\nmásodik sor\"");
                using var csv = new TextFieldParser(new StringReader(csvText));
                csv.SetDelimiters(",");
                CollectionAssert.AreEqual(CsvHeader.Split(','), csv.ReadFields());
                var difference = csv.ReadFields()!;
                Assert.AreEqual(14, difference.Length);
                Assert.AreEqual("1", difference[0]);
                Assert.AreEqual("NotInIndex", difference[1]);
                Assert.AreEqual("true", difference[7]);
                StringAssert.EndsWith(difference[8], "Z");
                Assert.AreEqual("9007199254740993", difference[10]);
                Assert.AreEqual("", difference[12]);
                var secondDifference = csv.ReadFields()!;
                Assert.AreEqual(14, secondDifference.Length);
                Assert.AreEqual("2", secondDifference[0]);
                Assert.AreEqual("IsLastDraft", secondDifference[4]);
                Assert.AreEqual(InvalidFieldValue, secondDifference[6]);
                Assert.AreEqual("3", csv.ReadFields()![0]);
                Assert.IsNull(csv.ReadFields());
                using var summary = JsonDocument.Parse(await IoFile.ReadAllTextAsync(fileStore.SummaryPath(checkId)));
                Assert.AreEqual(3L, summary.RootElement.GetProperty("differences").GetInt64());
                Assert.AreEqual(3, summary.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.IsFalse(summary.RootElement.TryGetProperty("type", out _));

                var invalid = await ODataPostAsync(Route + "Repair", null,
                    $$"""{"checkId":"{{checkId:D}}","differenceIds":[1.4]}""");
                Assert.AreEqual(400, invalid.StatusCode, invalid.Result);

                var repairBody = $$"""{"checkId":"{{checkId:D}}","differenceIds":[1]}""";
                var repair = await RequestAsync(HttpMethods.Post, Route + "Repair", body: repairBody);
                Assert.AreEqual(202, repair.Response.StatusCode, ResponseText(repair));
                var acceptedRepair = Body(repair);
                var repairId = acceptedRepair.GetProperty("repairId").GetGuid();
                Assert.AreEqual("differenceIds", acceptedRepair.GetProperty("repairMode").GetString());
                Assert.AreEqual(1L, acceptedRepair.GetProperty("selectedDifferences").GetInt64());
                await WaitForCompletion(fileStore, checkId, repairId);
                var repairResultsPath = fileStore.RepairPath(fileStore.Read(checkId, repairId)!);
                var repairResults = await IoFile.ReadAllTextAsync(repairResultsPath);
                Assert.IsFalse(string.IsNullOrEmpty(repairResults));
                var repairStatus = await ODataGetAsync(Route + "GetReport", $"{statusQuery}&repairId={repairId:D}");
                using var repairJson = JsonDocument.Parse(repairStatus.Result);
                Assert.AreEqual(1, repairJson.RootElement.GetProperty("summary").GetProperty("repairedVersions").GetInt32());
                CollectionAssert.AreEqual(new[] { "NotInIndex" },
                    repairJson.RootElement.GetProperty("repairKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());

                var repairByKind = await ODataPostAsync(Route + "Repair", null,
                    $$"""{"checkId":"{{checkId:D}}","kinds":["NotInIndex"]}""");
                Assert.AreEqual(202, repairByKind.StatusCode, repairByKind.Result);
                using var byKind = JsonDocument.Parse(repairByKind.Result);
                var repairByKindId = byKind.RootElement.GetProperty("repairId").GetGuid();
                Assert.AreEqual("kinds", byKind.RootElement.GetProperty("repairMode").GetString());
                CollectionAssert.AreEqual(new[] { "NotInIndex" },
                    byKind.RootElement.GetProperty("repairKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());
                await WaitForCompletion(fileStore, checkId, repairByKindId);

                Assert.AreNotEqual(repairId, repairByKindId);
                var secondResultsPath = fileStore.RepairPath(fileStore.Read(checkId, repairByKindId)!);
                Assert.IsTrue(IoFile.Exists(secondResultsPath));
                Assert.AreEqual(repairResults, await IoFile.ReadAllTextAsync(repairResultsPath));
                var previousStatus = await ODataGetAsync(Route + "GetReport", $"{statusQuery}&repairId={repairId:D}");
                Assert.AreEqual(200, previousStatus.StatusCode, previousStatus.Result);
                Assert.AreEqual(repairStatus.Result, previousStatus.Result);

                var fake = (FakeProvider)services.GetRequiredService<IIndexIntegrityProvider>();
                var repairCalls = fake.RepairCalls;
                var allRepair = await RequestAsync(HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{checkId:D}}","kinds":"aLl"}""",
                    setup: request => request.Headers["Idempotency-Key"] = "all");
                Assert.AreEqual(202, allRepair.Response.StatusCode, ResponseText(allRepair));
                var allRepairId = Body(allRepair).GetProperty("repairId").GetGuid();
                await WaitForCompletion(fileStore, checkId, allRepairId);

                var repeatAll = await RequestAsync(HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{checkId:D}}","kinds":["ALL"]}""",
                    setup: request => request.Headers["Idempotency-Key"] = "all");
                Assert.AreEqual(200, repeatAll.Response.StatusCode, ResponseText(repeatAll));
                var allStatus = Body(repeatAll);
                Assert.AreEqual(allRepairId, allStatus.GetProperty("repairId").GetGuid());
                Assert.AreEqual("all", allStatus.GetProperty("repairMode").GetString());
                Assert.AreEqual(3L, allStatus.GetProperty("selectedDifferences").GetInt64());
                var allSummary = allStatus.GetProperty("summary");
                Assert.AreEqual(3L, allSummary.GetProperty("selectedDifferences").GetInt64());
                Assert.AreEqual(2, allSummary.GetProperty("repairedVersions").GetInt32());
                var counts = allSummary.GetProperty("countsByStatus");
                Assert.AreEqual(2L, counts.GetProperty("repaired").GetInt64());
                Assert.AreEqual(1L, counts.GetProperty("already_repaired").GetInt64());
                Assert.AreEqual(repairCalls + 2, fake.RepairCalls);
                var repairedTypes = await GetDifferenceTypesAsync(checkId);
                Assert.AreEqual(3, repairedTypes.Length);
                Assert.IsTrue(repairedTypes.All(type => type.GetProperty("found").GetInt64() == 1 &&
                    type.GetProperty("repaired").GetInt64() == 1));
                var allResultsPath = fileStore.RepairPath(fileStore.Read(checkId, allRepairId)!);
                CollectionAssert.AreEqual(new[]
                {
                    new IndexIntegrityRepairItem(1, 42, "repaired"),
                    new IndexIntegrityRepairItem(2, 43, "repaired"),
                    new IndexIntegrityRepairItem(3, 43, "already_repaired")
                }, IoFile.ReadLines(allResultsPath)
                    .Select(line => JsonSerializer.Deserialize<IndexIntegrityRepairItem>(line,
                        IndexIntegrityFileStore.Json)!).ToArray());

                var incompatibleSelection = await ODataPostAsync(Route + "Repair", null,
                    $$"""{"checkId":"{{checkId:D}}","differenceIds":[1],"kinds":"All"}""");
                Assert.AreEqual(400, incompatibleSelection.StatusCode, incompatibleSelection.Result);

                var listed = (await GetRunsAsync()).Single();
                Assert.AreEqual(checkId, listed.GetProperty("checkId").GetGuid());
                Assert.AreEqual(3L, listed.GetProperty("differences").GetInt64());
                AssertListedRunState(listed, fileStore.Read(checkId, checkId)!);
                Assert.IsFalse(listed.TryGetProperty("repairIds", out _));
                var listedRepairs = listed.GetProperty("repairs").EnumerateArray().ToArray();
                CollectionAssert.AreEquivalent(new[] { repairId, repairByKindId, allRepairId },
                    listedRepairs.Select(run => run.GetProperty("repairId").GetGuid()).ToArray());
                CollectionAssert.AreEquivalent(new[] { "differenceIds", "kinds", "all" },
                    listedRepairs.Select(run => run.GetProperty("repairMode").GetString()).ToArray());
                var countByRepair = listedRepairs.ToDictionary(run => run.GetProperty("repairId").GetGuid(),
                    run => run.GetProperty("selectedDifferences").GetInt64());
                Assert.AreEqual(1L, countByRepair[repairId]);
                Assert.AreEqual(1L, countByRepair[repairByKindId]);
                Assert.AreEqual(3L, countByRepair[allRepairId]);
                Assert.AreEqual(4L, listedRepairs.Sum(run => run.GetProperty("repairedVersions").GetInt64()));
                var listedById = listedRepairs.Single(run => run.GetProperty("repairId").GetGuid() == repairId);
                CollectionAssert.AreEqual(new[] { "NotInIndex" },
                    listedById.GetProperty("repairKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());
                foreach (var listedRepair in listedRepairs)
                    AssertListedRunState(listedRepair,
                        fileStore.Read(checkId, listedRepair.GetProperty("repairId").GetGuid())!);

                var missingDifference = await RequestAsync(HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{checkId:D}}","differenceIds":[1,999]}""");
                Assert.AreEqual(202, missingDifference.Response.StatusCode, ResponseText(missingDifference));
                var missingDifferenceRepairId = Body(missingDifference).GetProperty("repairId").GetGuid();
                await WaitForCompletion(fileStore, checkId, missingDifferenceRepairId, expectedStatus: "failed");
                var failedRepair = fileStore.Read(checkId, missingDifferenceRepairId)!;
                Assert.AreEqual("invalid_selection", failedRepair.Error);
                Assert.IsFalse(IoFile.Exists(fileStore.RepairPath(failedRepair)));

                const string legacyRow = """{"differenceId":1,"kind":"NotInIndex","versionId":42,"repairableByVersionId":true}""";
                var legacyContent = legacyRow + "\n";
                var legacyBytes = Encoding.UTF8.GetBytes(legacyContent);
                var jsonReportPath = Path.ChangeExtension(reportPath, ".jsonl");
                await IoFile.WriteAllBytesAsync(jsonReportPath, legacyBytes);
                IoFile.Delete(reportPath);
                var legacyCheck = fileStore.Read(checkId, checkId)!;
                legacyCheck.ReportLength = legacyBytes.LongLength;
                legacyCheck.Summary = JsonSerializer.SerializeToElement(new { schemaVersion = 2, differences = 1L });
                fileStore.Save(legacyCheck);

                var legacyDownload = await RequestAsync(HttpMethods.Get, Route + "GetReport", $"?checkId={checkId:D}");
                Assert.AreEqual(200, legacyDownload.Response.StatusCode, ResponseText(legacyDownload));
                Assert.AreEqual("application/x-ndjson", legacyDownload.Response.ContentType);
                Assert.AreEqual("attachment; filename=\"comparison.jsonl\"",
                    legacyDownload.Response.Headers.ContentDisposition.ToString());
                Assert.AreEqual(legacyContent, ResponseText(legacyDownload));

                var legacyReportPath = Path.Combine(Path.GetDirectoryName(reportPath)!, $"comparison-{checkId:D}.jsonl");
                IoFile.Move(jsonReportPath, legacyReportPath);
                var legacyRepair = await RequestAsync(HttpMethods.Post, Route + "Repair", body: repairBody);
                Assert.AreEqual(202, legacyRepair.Response.StatusCode, ResponseText(legacyRepair));
                await WaitForCompletion(fileStore, checkId, Body(legacyRepair).GetProperty("repairId").GetGuid());
                var legacyType = (await GetDifferenceTypesAsync(checkId)).Single();
                Assert.AreEqual("NotInIndex", legacyType.GetProperty("kind").GetString());
                Assert.AreEqual(1L, legacyType.GetProperty("found").GetInt64());
                Assert.AreEqual(1L, legacyType.GetProperty("repaired").GetInt64());

                fake.ProviderId = "replacement";
                var incompatible = await RequestAsync(HttpMethods.Post, Route + "Repair", body: repairBody);
                Assert.AreEqual(409, incompatible.Response.StatusCode);
                Assert.AreEqual("incompatible_provider", Body(incompatible).GetProperty("error").GetString());

                fake.ReportDifferences = false;
                var use = fileStore.OpenReport(checkId)!;
                Guid nextId;
                try
                {
                    var next = await RequestAsync(HttpMethods.Post, Route + "StartCheck", body: "{}");
                    nextId = Body(next).GetProperty("checkId").GetGuid();
                    await WaitForCompletion(fileStore, nextId, nextId);
                    Assert.IsTrue(IoFile.Exists(legacyReportPath));
                    CollectionAssert.AreEqual(new[] { nextId, checkId }, (await GetRunsAsync())
                        .Select(run => run.GetProperty("checkId").GetGuid()).ToArray());
                }
                finally { use.Dispose(); }
                Assert.IsNull(fileStore.Read(checkId, checkId));
                var remaining = (await GetRunsAsync()).Single();
                Assert.AreEqual(nextId, remaining.GetProperty("checkId").GetGuid());
                Assert.AreEqual(0L, remaining.GetProperty("differences").GetInt64());
                Assert.AreEqual(0, remaining.GetProperty("repairs").GetArrayLength());

                var emptyDownload = await RequestAsync(HttpMethods.Get, Route + "GetReport", $"?checkId={nextId:D}");
                Assert.AreEqual(200, emptyDownload.Response.StatusCode, ResponseText(emptyDownload));
                Assert.AreEqual(CsvHeader + "\r\n", ResponseText(emptyDownload));

                var emptyRepair = await RequestAsync(HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{nextId:D}}","kinds":"All"}""");
                Assert.AreEqual(202, emptyRepair.Response.StatusCode, ResponseText(emptyRepair));
                var emptyRepairId = Body(emptyRepair).GetProperty("repairId").GetGuid();
                await WaitForCompletion(fileStore, nextId, emptyRepairId);
                var emptyStatus = await RequestAsync(HttpMethods.Get, Route + "GetReport",
                    $"?checkId={nextId:D}&view=status&repairId={emptyRepairId:D}");
                Assert.AreEqual(200, emptyStatus.Response.StatusCode, ResponseText(emptyStatus));
                Assert.AreEqual(0, Body(emptyStatus).GetProperty("summary").GetProperty("selectedDifferences").GetInt32());
                Assert.AreEqual(0L, Body(emptyStatus).GetProperty("selectedDifferences").GetInt64());
                Assert.AreEqual(0, (await GetDifferenceTypesAsync(nextId)).Length);
            }
            finally
            {
                User.Current = previousUser;
                await worker.StopAsync(CancellationToken.None);
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        });
    }

    private async System.Threading.Tasks.Task<JsonElement[]> GetDifferenceTypesAsync(Guid checkId)
    {
        var response = await RequestAsync(HttpMethods.Get, Route + "GetReport", $"?checkId={checkId:D}&view=types");
        Assert.AreEqual(200, response.Response.StatusCode, ResponseText(response));
        return Body(response).GetProperty("types").EnumerateArray().ToArray();
    }

    private async System.Threading.Tasks.Task<JsonElement[]> GetRunsAsync()
    {
        var response = await RequestAsync(HttpMethods.Get, Route + "GetRuns");
        Assert.AreEqual(200, response.Response.StatusCode, ResponseText(response));
        Assert.AreEqual("no-store", response.Response.Headers.CacheControl.ToString());
        return Body(response).GetProperty("checks").EnumerateArray().ToArray();
    }

    private static void AssertListedRunState(JsonElement listed, IntegrityRun saved)
    {
        Assert.AreEqual(saved.Status, listed.GetProperty("status").GetString());
        Assert.IsFalse(listed.TryGetProperty("finishedAtUtc", out _));
        Assert.AreEqual(saved.StartedAtUtc!.Value, listed.GetProperty("startedAtUtc").GetDateTimeOffset());
        Assert.AreEqual(saved.DurationMs!.Value, listed.GetProperty("durationMs").GetInt64());
    }

    private async System.Threading.Tasks.Task<HttpContext> RequestAsync(string method, string path,
        string? query = null, string? body = null, Action<HttpRequest>? setup = null)
    {
        var context = CreateHttpContext(path, query);
        var responseBody = context.Response.Body;
        var response = new ResponseFeature();
        context.Features.Set<IHttpResponseFeature>(response);
        context.Features.Set<IHttpResponseBodyFeature>(new ResponseBodyFeature(responseBody, response));
        context.Request.Method = method;
        if (body != null)
        {
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            context.Request.ContentLength = context.Request.Body.Length;
            context.Request.ContentType = "application/json";
        }
        setup?.Invoke(context.Request);
        var middleware = new ODataMiddleware(null, null, null, NullLogger<ODataMiddleware>.Instance);
        await middleware.ProcessRequestAsync(context, ODataRequest.Parse(context));
        return context;
    }

    private static async Task WaitForCompletion(IndexIntegrityFileStore files, Guid checkId, Guid runId,
        string expectedStatus = "completed")
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = files.Read(checkId, runId);
        while (run?.Active == true)
        {
            await Task.Delay(10, timeout.Token);
            run = files.Read(checkId, runId);
        }
        Assert.AreEqual(expectedStatus, run?.Status, run?.Error);
    }

    private static string ResponseText(HttpContext context) =>
        Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    private static JsonElement Body(HttpContext context)
    {
        using var doc = JsonDocument.Parse(ResponseText(context));
        return doc.RootElement.Clone();
    }

    private sealed class ResponseFeature : HttpResponseFeature
    {
        public bool Started { get; set; }
        public override bool HasStarted => Started;
    }

    private sealed class ResponseBodyFeature(Stream stream, ResponseFeature response) : StreamResponseBodyFeature(stream)
    {
        public override Task StartAsync(CancellationToken cancellationToken = default)
        {
            response.Started = true;
            return base.StartAsync(cancellationToken);
        }
    }

    private sealed class WebEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "IntegrityTests";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class BatchRepairProvider : InMemoryDataProvider, IIndexIntegrityProvider,
        IIndexIntegrityVersionRepairProvider, IIndexIntegrityWriter
    {
        public List<int[]> Reads { get; } = new();
        public List<IndexIntegrityUpdate[]> Writes { get; } = new();
        public int FailRead { get; set; }
        public string ProviderId => "batch-fake";
        public int RepairFormatVersion => 1;
        public IndexIntegrityCapabilities GetCapabilities() => new(true, true, "batch-test-index");

        public System.Threading.Tasks.Task<IndexIntegrityCheckResult> CheckAsync(IndexIntegrityWork work,
            Action<Difference> report, CancellationToken cancellationToken)
        {
            for (var id = 1; id <= 129; id++)
                report(new(DifferenceKind.NotInIndex, id));
            report(new(DifferenceKind.DifferentNodeTimestamp, 129, Field: "NodeTimestamp"));
            report(new(DifferenceKind.MissingField, 129, Field: "VersionId"));
            var utc = DateTimeOffset.UtcNow;
            var phase = new IndexIntegrityPhase(utc, utc, 0, utc);
            return Task.FromResult(new IndexIntegrityCheckResult(new(129, 0, 0), 129, 2, 3, 2, [],
                phase, phase, phase));
        }

        public Task RepairAsync(IndexIntegrityWork work, IReadOnlyList<IndexIntegritySelection> selection,
            Action<IndexIntegrityRepairItem> report, CancellationToken cancellationToken) => throw new NotSupportedException();

        public System.Threading.Tasks.Task<IReadOnlyDictionary<int, string>> RepairVersionsAsync(IndexIntegrityWork work,
            IReadOnlyCollection<int> versionIds, CancellationToken cancellationToken) =>
            new IndexIntegrityRepairService(new DataStore(this, NullLogger<DataStore>.Instance))
                .RepairAsync((IndexManager)Providers.Instance.IndexManager, this, versionIds, cancellationToken);

        public override System.Threading.Tasks.Task<IEnumerable<IndexDocumentData>> LoadIndexDocumentsAsync(
            IEnumerable<int> versionIds, CancellationToken cancellationToken)
        {
            var ids = versionIds.ToArray();
            Reads.Add(ids);
            if (Reads.Count == FailRead)
                throw new IOException("SQL read failed.");

            var excludedType = Providers.Instance.IndexManager.GetNotIndexedNodeTypes().First();
            return Task.FromResult<IEnumerable<IndexDocumentData>>(ids.Where(id => id != 1).Select(id =>
            {
                var document = new IndexDocument
                {
                    new IndexField(IndexFieldName.NodeId, id, IndexingMode.AnalyzedNoNorms, IndexStoringMode.Yes,
                        IndexTermVector.No),
                    new IndexField(IndexFieldName.VersionId, id, IndexingMode.AnalyzedNoNorms, IndexStoringMode.Yes,
                        IndexTermVector.No)
                };
                if (id == 4)
                    document.Add(new IndexField(IndexFieldName.VersionId, "invalid", IndexingMode.NotAnalyzed,
                        IndexStoringMode.Yes, IndexTermVector.No));
                return new IndexDocumentData(id is 3 or 5 ? null! : document, id == 3 ? "[" : null!)
                {
                    VersionId = id,
                    NodeId = id,
                    NodeTypeId = id == 2 ? excludedType : 0,
                    Path = $"/Root/Contents/{id}"
                };
            }).ToArray());
        }

        public void ApplyIntegrityRepairs(IReadOnlyList<IndexIntegrityUpdate> updates, CancellationToken cancellationToken) =>
            Writes.Add(updates.ToArray());
    }

    private sealed class FakeProvider : IIndexIntegrityProvider
    {
        public string ProviderId { get; set; } = "fake";
        public bool ReportDifferences { get; set; } = true;
        public int RepairCalls { get; private set; }
        public int RepairFormatVersion => 1;
        public IndexIntegrityCapabilities GetCapabilities() => new(true, true, "test-index");

        public System.Threading.Tasks.Task<IndexIntegrityCheckResult> CheckAsync(IndexIntegrityWork work,
            Action<Difference> report, CancellationToken cancellationToken)
        {
            var utc = DateTimeOffset.UtcNow;
            if (ReportDifferences)
            {
                report(new(DifferenceKind.NotInIndex, 42, NodeId: 21)
                {
                    Database = new DatabaseVersion(42, 17, 21, 9_007_199_254_740_993, 42, 42, utc.UtcDateTime,
                        utc.UtcDateTime)
                });
                report(new(DifferenceKind.InvalidField, 43, NodeId: 22, Field: "IsLastDraft", Actual: InvalidFieldValue));
                report(new(DifferenceKind.DifferentVersionTimestamp, 43, NodeId: 22, Field: "VersionTimestamp",
                    Expected: 17L, Actual: 16L));
            }
            var phase = new IndexIntegrityPhase(utc, utc, 0, utc);
            return Task.FromResult(new IndexIntegrityCheckResult(new(1, 0, 0), 1, 2, 3, 2, [],
                phase, phase, phase));
        }

        public Task RepairAsync(IndexIntegrityWork work, IReadOnlyList<IndexIntegritySelection> selection,
            Action<IndexIntegrityRepairItem> report, CancellationToken cancellationToken)
        {
            var item = selection.Single();
            RepairCalls++;
            report(new(item.DifferenceId, item.VersionId, "repaired"));
            return Task.CompletedTask;
        }
    }
}
