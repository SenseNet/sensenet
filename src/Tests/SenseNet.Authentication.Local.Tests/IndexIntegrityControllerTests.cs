#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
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
using SenseNet.ContentRepository.Security;
using SenseNet.ContentRepository.Security.ApiKeys;
using SenseNet.ContentRepository.Storage.Data;
using SenseNet.ContentRepository.Storage.Security;
using SenseNet.Extensions.DependencyInjection;
using SenseNet.OData.Operations.IndexIntegrity;
using SenseNet.Search;
using SenseNet.Search.Indexing;
using SenseNet.Search.Indexing.Integrity;
using Task = System.Threading.Tasks.Task;
using IoFile = System.IO.File;

namespace SenseNet.Authentication.Local.Tests;

public partial class AdminPagesTests
{
    private const string Route = "/portal/admin/index-integrity/";
    private const string CsvHeader = "differenceId,kind,versionId,nodeId,field,expected,actual,repairableByVersionId," +
        "nodeModificationDateUtc,versionModificationDateUtc,sqlNodeTimestamp,sqlVersionTimestamp," +
        "indexNodeTimestamp,indexVersionTimestamp,path";
    private const string FirstDifferencePath = "/Root/A, \"árvíz\"";
    private const string InvalidFieldValue = "hibás, \"érték\"\r\nmásodik sor";

    [TestMethod]
    public async Task IndexIntegrity_MergesReportChunksInPathOrder()
    {
        const int differenceCount = 4100;
        var scratch = Directory.CreateTempSubdirectory("sensenet-integrity-sort-");
        try
        {
            var report = Path.Combine(scratch.FullName, "comparison.csv");
            using (var writer = new IndexIntegrityReportWriter(report, () => { }))
            {
                for (var versionId = 1; versionId <= differenceCount; versionId++)
                {
                    var path = versionId switch
                    {
                        1 => "/Root/Same, \"árvíz\"",
                        differenceCount => "/root/same, \"árvíz\"",
                        2 => null,
                        _ => $"/Root/item-{differenceCount - versionId:D4}"
                    };
                    writer.Write(new(DifferenceKind.NotInIndex, versionId) { Path = path });
                }
                writer.CompleteReport(CancellationToken.None);
            }
            StringAssert.Contains(IoFile.ReadAllText(report), "\"/Root/Same, \"\"árvíz\"\"\"");

            var check = new IntegrityRun(Guid.Empty, Guid.Empty, "test-source", "test-provider", 1, 0,
                null, "", DateTimeOffset.UtcNow)
            {
                Summary = JsonSerializer.SerializeToElement(new { schemaVersion = 4, differences = differenceCount })
            };
            using var stream = IoFile.OpenRead(report);
            var actual = new List<int?>();
            await foreach (var difference in IndexIntegrityReportWriter.ReadSelectionAsync(stream, check,
                               new([1, 4098, 4099, 4100], null), CancellationToken.None))
                actual.Add(difference.RepairVersionId);

            CollectionAssert.AreEqual(new int?[] { 4099, 1, 4100, 2 }, actual.ToArray());
            CollectionAssert.AreEqual(new[] { report }, Directory.GetFiles(scratch.FullName));
        }
        finally { scratch.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task IndexIntegrity_ReadsRepairSelectionFromCsvWithoutPath()
    {
        var scratch = Directory.CreateTempSubdirectory("sensenet-integrity-v3-");
        try
        {
            var report = Path.Combine(scratch.FullName, "comparison.csv");
            var header = CsvHeader[..CsvHeader.LastIndexOf(',')];
            var row = string.Join(',', new[] { "1", "NotInIndex", "42", "", "", "", "", "true",
                "", "", "", "", "", "" });
            await IoFile.WriteAllLinesAsync(report, [header, row]);
            var check = new IntegrityRun(Guid.Empty, Guid.Empty, "test-source", "test-provider", 1, 0,
                null, "", DateTimeOffset.UtcNow)
            {
                Summary = JsonSerializer.SerializeToElement(new { schemaVersion = 3, differences = 1 })
            };
            using var stream = IoFile.OpenRead(report);
            var selected = new List<int?>();
            await foreach (var difference in IndexIntegrityReportWriter.ReadSelectionAsync(stream, check,
                               new([1], null), CancellationToken.None))
                selected.Add(difference.RepairVersionId);

            CollectionAssert.AreEqual(new int?[] { 42 }, selected.ToArray());
        }
        finally { scratch.Delete(recursive: true); }
    }

    [TestMethod]
    public Task IndexIntegrity_IsOptIn() => Test(
        builder => builder.UseAccessProvider(new UserAccessProvider()), async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "sensenet-integrity-test-" + Guid.NewGuid());
        using var server = CreateIntegrityServer(root,
            services => services.AddSenseNetIndexIntegrityChecker<FakeProvider>(new ConfigurationBuilder().Build()),
            apiOnly: true);
        Assert.IsNull(server.Services.GetService<IIndexIntegrityProvider>());
        Assert.IsNull(server.Services.GetService<IndexIntegrityWorker>());
        Assert.IsNull(server.Services.GetService<IndexIntegrityFileStore>());
        using var client = await CreateIntegrityClientAsync(server);
        var response = await RequestAsync(client, HttpMethods.Get, Route + "GetRuns");
        Assert.AreEqual(404, response.StatusCode);
    });

    [TestMethod]
    public Task IndexIntegrity_DefaultProviderRejectsRepair() => Test(
        builder => builder.UseAccessProvider(new UserAccessProvider()), async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "sensenet-integrity-test-" + Guid.NewGuid());
        using var server = CreateIntegrityServer(root, services =>
            services.AddSenseNetIndexIntegrityChecker(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Enabled"] = "true" }).Build()),
            apiOnly: true);
        using var client = await CreateIntegrityClientAsync(server);
        var provider = server.Services.GetRequiredService<IIndexIntegrityProvider>();
        Assert.IsInstanceOfType<DefaultIndexIntegrityProvider>(provider);
        await Assert.ThrowsExceptionAsync<NotSupportedException>(() =>
            provider.RepairAsync(new(string.Empty, () => { }), [], _ => { }, CancellationToken.None));

        var repair = await RequestAsync(client, HttpMethods.Post, Route + "Repair",
            body: $$"""{"checkId":"{{Guid.NewGuid():D}}","kinds":"All"}""");
        Assert.AreEqual(501, repair.StatusCode, repair.Text);
        Assert.AreEqual("unsupported_operation", Body(repair).GetProperty("error").GetString());
        Assert.AreEqual(0, (await GetRunsAsync(client)).Length);
    });

    [TestMethod]
    public Task IndexIntegrity_StartCheckStartsStoppedIndex() => Test(
        builder => builder.UseAccessProvider(new UserAccessProvider()).StartIndexingEngine(false), async () =>
    {
        var indexManager = Providers.Instance.IndexManager;
        Assert.IsFalse(indexManager.Running);

        var root = Directory.CreateTempSubdirectory("sensenet-integrity-test-");
        try
        {
            using var server = CreateIntegrityServer(root.FullName, services =>
                services.AddSenseNetIndexIntegrityChecker<FakeProvider>(new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Enabled"] = "true",
                        ["MinimumFreeBytes"] = "0"
                    }).Build()), apiOnly: true);
            using var client = await CreateIntegrityClientAsync(server);

            var start = await RequestAsync(client, HttpMethods.Post, Route + "StartCheck", body: "{}");
            Assert.AreEqual(202, start.StatusCode, start.Text);
            Assert.IsTrue(indexManager.Running);
            var checkId = Body(start).GetProperty("checkId").GetGuid();
            await WaitForCompletion(server.Services.GetRequiredService<IndexIntegrityFileStore>(), checkId, checkId);

            var report = await RequestAsync(client, HttpMethods.Get, Route + "GetReport", $"?checkId={checkId:D}");
            Assert.AreEqual(200, report.StatusCode, report.Text);
            using var csv = new TextFieldParser(new StringReader(report.Text));
            csv.SetDelimiters(",");
            CollectionAssert.AreEqual(CsvHeader.Split(','), csv.ReadFields());
            Assert.AreEqual(FirstDifferencePath, csv.ReadFields()![^1]);
        }
        finally
        {
            if (indexManager.Running)
                indexManager.ShutDown();
            root.Delete(recursive: true);
        }
    });

    [TestMethod]
    public Task IndexIntegrity_PreservesSubtreeRootsInRepairHistory() =>
        Test(builder => builder.UseAccessProvider(new UserAccessProvider()), async () =>
        {
            var root = Directory.CreateTempSubdirectory("sensenet-integrity-test-");
            try
            {
                using var server = CreateIntegrityServer(root.FullName, services =>
                    services.AddSenseNetIndexIntegrityChecker<FakeProvider>(new ConfigurationBuilder()
                        .AddInMemoryCollection(new Dictionary<string, string?>
                        {
                            ["Enabled"] = "true",
                            ["MinimumFreeBytes"] = "0"
                        }).Build()));
                using var client = await CreateIntegrityClientAsync(server);
                var files = server.Services.GetRequiredService<IndexIntegrityFileStore>();
                var start = await RequestAsync(client, HttpMethods.Post, Route + "StartCheck", body: "{}");
                Assert.AreEqual(202, start.StatusCode, start.Text);
                var checkId = Body(start).GetProperty("checkId").GetGuid();
                await WaitForCompletion(files, checkId, checkId);

                string?[] roots = [FirstDifferencePath, "/Root/b", null];
                var body = JsonSerializer.Serialize(new { checkId, differenceIds = new[] { 1, 2, 3 }, subtreeRoots = roots });
                var repair = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body: body);
                Assert.AreEqual(202, repair.StatusCode, repair.Text);
                var repairId = Body(repair).GetProperty("repairId").GetGuid();
                await WaitForCompletion(files, checkId, repairId);

                var status = await RequestAsync(client, HttpMethods.Get, Route + "GetReport",
                    $"?checkId={checkId:D}&view=status&repairId={repairId:D}");
                Assert.AreEqual(200, status.StatusCode, status.Text);
                var listed = (await GetRunsAsync(client)).Single().GetProperty("repairs").EnumerateArray().Single();
                foreach (var run in new[] { Body(repair), Body(status), listed })
                    CollectionAssert.AreEqual(roots,
                        run.GetProperty("subtreeRoots").EnumerateArray().Select(path => path.GetString()).ToArray());
            }
            finally
            {
                root.Delete(recursive: true);
            }
        });

    [TestMethod]
    public Task IndexIntegrity_RepairsDistinctVersionsInSqlBatches()
    {
        var root = Path.Combine(Path.GetTempPath(), "sensenet-integrity-test-" + Guid.NewGuid());
        return Test(builder => builder.UseAccessProvider(new UserAccessProvider()), async () =>
        {
            using var server = CreateIntegrityServer(root, services =>
                services.AddSenseNetIndexIntegrityChecker<BatchRepairProvider>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Enabled"] = "true",
                    ["MinimumFreeBytes"] = "0"
                }).Build()));
            using var client = await CreateIntegrityClientAsync(server);
            var services = server.Services;
            var files = services.GetRequiredService<IndexIntegrityFileStore>();
            var worker = services.GetRequiredService<IndexIntegrityWorker>();
            var provider = (BatchRepairProvider)services.GetRequiredService<IIndexIntegrityProvider>();
            try
            {
                var start = await RequestAsync(client, HttpMethods.Post, Route + "StartCheck", body: "{}");
                Assert.AreEqual(202, start.StatusCode, start.Text);
                var checkId = Body(start).GetProperty("checkId").GetGuid();
                await WaitForCompletion(files, checkId, checkId);

                var body = $$"""{"checkId":"{{checkId:D}}","kinds":"All"}""";
                var repair = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body: body);
                Assert.AreEqual(202, repair.StatusCode, repair.Text);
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
                var types = await GetDifferenceTypesAsync(client, checkId);
                Assert.AreEqual(131L, types.Sum(type => type.GetProperty("found").GetInt64()));
                Assert.AreEqual(127L, types.Sum(type => type.GetProperty("repaired").GetInt64()));

                provider.RepairInvalidDocuments = true;
                provider.FailRead = 4;
                var failed = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body: body);
                Assert.AreEqual(202, failed.StatusCode, failed.Text);
                var failedId = Body(failed).GetProperty("repairId").GetGuid();
                await WaitForCompletion(files, checkId, failedId, expectedStatus: "failed");
                Assert.AreEqual(4, provider.Reads.Count);
                Assert.AreEqual(3, provider.Writes.Count);
                Assert.AreEqual(provider.Writes[2].Length,
                    files.Read(checkId, failedId)!.Summary!.Value.GetProperty("repairedVersions").GetInt32());
                var repairs = (await GetRunsAsync(client)).Single().GetProperty("repairs").EnumerateArray();
                var repairedVersionsByRun = repairs.ToDictionary(item => item.GetProperty("repairId").GetGuid(),
                    item => item.GetProperty("repairedVersions").GetInt64());
                Assert.AreEqual(126L, repairedVersionsByRun[repairId]);
                Assert.AreEqual((long)provider.Writes[2].Length, repairedVersionsByRun[failedId]);
                Assert.AreEqual(129, (await GetReportStatisticsAsync(client, checkId))
                    .GetProperty("repairedVersions").GetInt32());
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
        return TestAdminPageUserFallback(async () =>
        {
            var (configuredUser, configuredKey) = await CreateUserRequiringFallbackAsync("IndexIntegrityApiConfiguredUser");
            var (_, unconfiguredKey) = await CreateUserRequiringFallbackAsync("IndexIntegrityApiUnconfiguredUser");
            using var server = CreateIntegrityServer(root, services =>
            {
                ConfigureAdminPageUsers(services, configuredUser.Path);
                services.AddSenseNetIndexIntegrityChecker<FakeProvider>(new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Enabled"] = "true",
                        ["MinimumFreeBytes"] = "0"
                    }).Build());
            });
            using var client = await CreateIntegrityClientAsync(server);
            using var anonymousClient = CreateClient(server);
            var services = server.Services;
            var fileStore = services.GetRequiredService<IndexIntegrityFileStore>();
            var worker = services.GetRequiredService<IndexIntegrityWorker>();
            try
            {
                var anonymous = await RequestAsync(anonymousClient, HttpMethods.Post, Route + "StartCheck", body: "{}");
                Assert.AreEqual(403, anonymous.StatusCode, anonymous.Text);
                var anonymousRuns = await RequestAsync(anonymousClient, HttpMethods.Get, Route + "GetRuns");
                Assert.AreEqual(403, anonymousRuns.StatusCode, anonymousRuns.Text);

                Assert.AreEqual(0, (await GetRunsAsync(client)).Length);

                var unconfiguredRuns = await RequestAsync(anonymousClient, HttpMethods.Get, Route + "GetRuns",
                    setup: request => request.Headers.Add("apikey", unconfiguredKey.Value));
                Assert.AreEqual(403, unconfiguredRuns.StatusCode, unconfiguredRuns.Text);
                var configuredRuns = await RequestAsync(anonymousClient, HttpMethods.Get, Route + "GetRuns",
                    setup: request => request.Headers.Add("apikey", configuredKey.Value));
                Assert.AreEqual(200, configuredRuns.StatusCode, configuredRuns.Text);

                var cookieHeader = "SenseNetApiKey=" + client.DefaultRequestHeaders.GetValues("apikey").Single();
                var cookie = await RequestAsync(anonymousClient, HttpMethods.Post, Route + "StartCheck", body: "{}",
                    setup: request => request.Headers.Add("Cookie", cookieHeader));
                Assert.AreEqual(403, cookie.StatusCode);
                Assert.AreEqual("invalid_antiforgery_token", Body(cookie).GetProperty("error").GetString());

                using var page = await GetWithCookie(anonymousClient, Route.TrimEnd('/'), cookieHeader);
                var (token, antiforgeryCookie) = await ReadForm(page);
                var start = await RequestAsync(anonymousClient, HttpMethods.Post, Route + "StartCheck", body: "{}",
                    setup: request =>
                    {
                        request.Headers.Add("Cookie", $"{cookieHeader}; {antiforgeryCookie}");
                        request.Headers.Add("RequestVerificationToken", token);
                        request.Headers.Add("Idempotency-Key", "check");
                    });
                Assert.AreEqual(202, start.StatusCode, start.Text);
                var checkId = Body(start).GetProperty("checkId").GetGuid();
                await WaitForCompletion(fileStore, checkId, checkId);

                var retry = await RequestAsync(client, HttpMethods.Post, Route + "StartCheck", body: "{}",
                    setup: request => request.Headers.Add("Idempotency-Key", "check"));
                Assert.AreEqual(checkId, Body(retry).GetProperty("checkId").GetGuid());

                var statusQuery = $"?checkId={checkId:D}&view=status";
                var location = start.Headers.Location?.OriginalString;
                Assert.IsNotNull(location);
                Assert.AreEqual($"{Route}GetReport{statusQuery}", location);
                var status = await RequestAsync(client, HttpMethods.Get, location);
                Assert.AreEqual(200, status.StatusCode, status.Text);
                using var statusJson = JsonDocument.Parse(status.Text);
                Assert.AreEqual("completed", statusJson.RootElement.GetProperty("status").GetString());
                var statusSummary = statusJson.RootElement.GetProperty("summary");
                Assert.AreEqual(3L, statusSummary.GetProperty("differences").GetInt64());
                Assert.IsFalse(statusSummary.TryGetProperty("type", out _));
                var initialTypes = await GetDifferenceTypesAsync(client, checkId);
                CollectionAssert.AreEquivalent(new[] { "DifferentVersionTimestamp", "InvalidField", "NotInIndex" },
                    initialTypes.Select(type => type.GetProperty("kind").GetString()).ToArray());
                Assert.IsTrue(initialTypes.All(type => type.GetProperty("found").GetInt64() == 1 &&
                    type.GetProperty("repaired").GetInt64() == 0));

                var download = await RequestAsync(client, HttpMethods.Get, Route + "GetReport", $"?checkId={checkId:D}");
                Assert.AreEqual(200, download.StatusCode, download.Text);
                Assert.AreEqual("text/csv; charset=utf-8", download.ContentHeaders.ContentType?.ToString());
                Assert.AreEqual((long)Encoding.UTF8.GetByteCount(download.Text), download.ContentHeaders.ContentLength);
                Assert.AreEqual("attachment", download.ContentHeaders.ContentDisposition?.DispositionType);
                Assert.AreEqual("comparison.csv", download.ContentHeaders.ContentDisposition?.FileNameStar);
                var reportPath = fileStore.ReportPath(checkId);
                Assert.AreEqual("comparison.csv", Path.GetFileName(reportPath));
                Assert.IsTrue(IoFile.Exists(reportPath));
                var csvText = download.Text;
                StringAssert.StartsWith(csvText, CsvHeader + "\r\n");
                StringAssert.Contains(csvText, "\"hibás, \"\"érték\"\"\r\nmásodik sor\"");
                using var csv = new TextFieldParser(new StringReader(csvText));
                csv.SetDelimiters(",");
                CollectionAssert.AreEqual(CsvHeader.Split(','), csv.ReadFields());
                var difference = csv.ReadFields()!;
                Assert.AreEqual(15, difference.Length);
                Assert.AreEqual("1", difference[0]);
                Assert.AreEqual("NotInIndex", difference[1]);
                Assert.AreEqual("true", difference[7]);
                StringAssert.EndsWith(difference[8], "Z");
                Assert.AreEqual("9007199254740993", difference[10]);
                Assert.AreEqual("", difference[12]);
                Assert.AreEqual(FirstDifferencePath, difference[14]);
                var secondDifference = csv.ReadFields()!;
                Assert.AreEqual(15, secondDifference.Length);
                Assert.AreEqual("2", secondDifference[0]);
                Assert.AreEqual("IsLastDraft", secondDifference[4]);
                Assert.AreEqual(InvalidFieldValue, secondDifference[6]);
                Assert.AreEqual("/Root/b", secondDifference[14]);
                var thirdDifference = csv.ReadFields()!;
                Assert.AreEqual("3", thirdDifference[0]);
                Assert.AreEqual("", thirdDifference[14]);
                Assert.IsNull(csv.ReadFields());
                using var summary = JsonDocument.Parse(await IoFile.ReadAllTextAsync(fileStore.SummaryPath(checkId)));
                Assert.AreEqual(3L, summary.RootElement.GetProperty("differences").GetInt64());
                Assert.AreEqual(4, summary.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.IsFalse(summary.RootElement.TryGetProperty("type", out _));

                var invalid = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body:
                    $$"""{"checkId":"{{checkId:D}}","differenceIds":[1.4]}""");
                Assert.AreEqual(400, invalid.StatusCode, invalid.Text);

                var repairBody = $$"""{"checkId":"{{checkId:D}}","differenceIds":[1],"selectionFilter":"notinindex"}""";
                var rejectedRepair = await RequestAsync(anonymousClient, HttpMethods.Post, Route + "Repair",
                    body: repairBody, setup: request => request.Headers.Add("Cookie", cookieHeader));
                Assert.AreEqual(403, rejectedRepair.StatusCode, rejectedRepair.Text);
                Assert.AreEqual("invalid_antiforgery_token", Body(rejectedRepair).GetProperty("error").GetString());
                var repair = await RequestAsync(anonymousClient, HttpMethods.Post, Route + "Repair",
                    body: repairBody, setup: request =>
                    {
                        request.Headers.Add("Cookie", $"{cookieHeader}; {antiforgeryCookie}");
                        request.Headers.Add("RequestVerificationToken", token);
                    });
                Assert.AreEqual(202, repair.StatusCode, repair.Text);
                var acceptedRepair = Body(repair);
                var repairId = acceptedRepair.GetProperty("repairId").GetGuid();
                Assert.AreEqual("differenceIds", acceptedRepair.GetProperty("repairMode").GetString());
                Assert.AreEqual("NotInIndex", acceptedRepair.GetProperty("selectionFilter").GetString());
                Assert.AreEqual(1L, acceptedRepair.GetProperty("selectedDifferences").GetInt64());
                await WaitForCompletion(fileStore, checkId, repairId);
                var repairResultsPath = fileStore.RepairPath(fileStore.Read(checkId, repairId)!);
                var repairResults = await IoFile.ReadAllTextAsync(repairResultsPath);
                Assert.IsFalse(string.IsNullOrEmpty(repairResults));
                var repairStatus = await RequestAsync(client, HttpMethods.Get, Route + "GetReport", $"{statusQuery}&repairId={repairId:D}");
                using var repairJson = JsonDocument.Parse(repairStatus.Text);
                Assert.AreEqual("NotInIndex", repairJson.RootElement.GetProperty("selectionFilter").GetString());
                Assert.AreEqual(1, repairJson.RootElement.GetProperty("summary").GetProperty("repairedVersions").GetInt32());
                CollectionAssert.AreEqual(new[] { "NotInIndex" },
                    repairJson.RootElement.GetProperty("repairKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());

                var repairByKind = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body:
                    $$"""{"checkId":"{{checkId:D}}","kinds":["NotInIndex"]}""");
                Assert.AreEqual(202, repairByKind.StatusCode, repairByKind.Text);
                using var byKind = JsonDocument.Parse(repairByKind.Text);
                var repairByKindId = byKind.RootElement.GetProperty("repairId").GetGuid();
                Assert.AreEqual("kinds", byKind.RootElement.GetProperty("repairMode").GetString());
                CollectionAssert.AreEqual(new[] { "NotInIndex" },
                    byKind.RootElement.GetProperty("repairKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());
                await WaitForCompletion(fileStore, checkId, repairByKindId);

                Assert.AreNotEqual(repairId, repairByKindId);
                var secondResultsPath = fileStore.RepairPath(fileStore.Read(checkId, repairByKindId)!);
                Assert.IsTrue(IoFile.Exists(secondResultsPath));
                Assert.AreEqual(repairResults, await IoFile.ReadAllTextAsync(repairResultsPath));
                var previousStatus = await RequestAsync(client, HttpMethods.Get, Route + "GetReport", $"{statusQuery}&repairId={repairId:D}");
                Assert.AreEqual(200, previousStatus.StatusCode, previousStatus.Text);
                Assert.AreEqual(repairStatus.Text, previousStatus.Text);

                var fake = (FakeProvider)services.GetRequiredService<IIndexIntegrityProvider>();
                var repairCalls = fake.RepairCalls;
                var allRepair = await RequestAsync(client, HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{checkId:D}}","kinds":"aLl"}""",
                    setup: request => request.Headers.Add("Idempotency-Key", "all"));
                Assert.AreEqual(202, allRepair.StatusCode, allRepair.Text);
                var allRepairId = Body(allRepair).GetProperty("repairId").GetGuid();
                await WaitForCompletion(fileStore, checkId, allRepairId);

                var repeatAll = await RequestAsync(client, HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{checkId:D}}","kinds":["ALL"]}""",
                    setup: request => request.Headers.Add("Idempotency-Key", "all"));
                Assert.AreEqual(200, repeatAll.StatusCode, repeatAll.Text);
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
                var repairedTypes = await GetDifferenceTypesAsync(client, checkId);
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

                var incompatibleSelection = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body:
                    $$"""{"checkId":"{{checkId:D}}","differenceIds":[1],"kinds":"All"}""");
                Assert.AreEqual(400, incompatibleSelection.StatusCode, incompatibleSelection.Text);

                var listed = (await GetRunsAsync(client)).Single();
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
                Assert.AreEqual(2, (await GetReportStatisticsAsync(client, checkId))
                    .GetProperty("repairedVersions").GetInt32());
                var listedById = listedRepairs.Single(run => run.GetProperty("repairId").GetGuid() == repairId);
                Assert.AreEqual("NotInIndex", listedById.GetProperty("selectionFilter").GetString());
                CollectionAssert.AreEqual(new[] { "NotInIndex" },
                    listedById.GetProperty("repairKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());
                foreach (var listedRepair in listedRepairs)
                    AssertListedRunState(listedRepair,
                        fileStore.Read(checkId, listedRepair.GetProperty("repairId").GetGuid())!);

                var specificAll = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body:
                    $$"""{"checkId":"{{checkId:D}}","differenceIds":[1],"selectionFilter":"All"}""");
                Assert.AreEqual(202, specificAll.StatusCode, specificAll.Text);
                var specificAllId = Body(specificAll).GetProperty("repairId").GetGuid();
                await WaitForCompletion(fileStore, checkId, specificAllId);

                var grouped = await RequestAsync(client, HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{checkId:D}}","differenceIds":[1,2],"selectedKinds":["invalidfield","NotInIndex","notinindex"]}""",
                    setup: request => request.Headers.Add("Idempotency-Key", "grouped"));
                Assert.AreEqual(202, grouped.StatusCode, grouped.Text);
                var groupedId = Body(grouped).GetProperty("repairId").GetGuid();
                await WaitForCompletion(fileStore, checkId, groupedId);
                var retryGrouped = await RequestAsync(client, HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{checkId:D}}","differenceIds":[2,1]}""",
                    setup: request => request.Headers.Add("Idempotency-Key", "grouped"));
                Assert.AreEqual(200, retryGrouped.StatusCode, retryGrouped.Text);
                Assert.AreEqual(groupedId, Body(retryGrouped).GetProperty("repairId").GetGuid());
                var groupedStatus = await RequestAsync(client, HttpMethods.Get, Route + "GetReport",
                    $"{statusQuery}&repairId={groupedId:D}");
                CollectionAssert.AreEqual(new[] { "NotInIndex", "InvalidField" },
                    Body(groupedStatus).GetProperty("selectedKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());
                var history = (await GetRunsAsync(client)).Single().GetProperty("repairs").EnumerateArray()
                    .ToDictionary(run => run.GetProperty("repairId").GetGuid());
                Assert.AreEqual("All", history[specificAllId].GetProperty("selectionFilter").GetString());
                CollectionAssert.AreEqual(new[] { "NotInIndex", "InvalidField" },
                    history[groupedId].GetProperty("selectedKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());

                var invalidOrigin = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body:
                    $$"""{"checkId":"{{checkId:D}}","differenceIds":[1],"selectionFilter":"All","selectedKinds":["NotInIndex"]}""");
                Assert.AreEqual(400, invalidOrigin.StatusCode, invalidOrigin.Text);

                var missingDifference = await RequestAsync(client, HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{checkId:D}}","differenceIds":[1,999]}""");
                Assert.AreEqual(202, missingDifference.StatusCode, missingDifference.Text);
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

                var legacyDownload = await RequestAsync(client, HttpMethods.Get, Route + "GetReport", $"?checkId={checkId:D}");
                Assert.AreEqual(200, legacyDownload.StatusCode, legacyDownload.Text);
                Assert.AreEqual("application/x-ndjson", legacyDownload.ContentHeaders.ContentType?.ToString());
                Assert.AreEqual("attachment", legacyDownload.ContentHeaders.ContentDisposition?.DispositionType);
                Assert.AreEqual("comparison.jsonl", legacyDownload.ContentHeaders.ContentDisposition?.FileNameStar);
                Assert.AreEqual(legacyContent, legacyDownload.Text);

                var legacyReportPath = Path.Combine(Path.GetDirectoryName(reportPath)!, $"comparison-{checkId:D}.jsonl");
                IoFile.Move(jsonReportPath, legacyReportPath);
                var legacyRepair = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body: repairBody);
                Assert.AreEqual(202, legacyRepair.StatusCode, legacyRepair.Text);
                await WaitForCompletion(fileStore, checkId, Body(legacyRepair).GetProperty("repairId").GetGuid());
                var legacyType = (await GetDifferenceTypesAsync(client, checkId)).Single();
                Assert.AreEqual("NotInIndex", legacyType.GetProperty("kind").GetString());
                Assert.AreEqual(1L, legacyType.GetProperty("found").GetInt64());
                Assert.AreEqual(1L, legacyType.GetProperty("repaired").GetInt64());

                fake.ProviderId = "replacement";
                var incompatible = await RequestAsync(client, HttpMethods.Post, Route + "Repair", body: repairBody);
                Assert.AreEqual(409, incompatible.StatusCode);
                Assert.AreEqual("incompatible_provider", Body(incompatible).GetProperty("error").GetString());

                fake.ReportDifferences = false;
                var use = fileStore.OpenReport(checkId)!;
                Guid nextId;
                try
                {
                    var next = await RequestAsync(client, HttpMethods.Post, Route + "StartCheck", body: "{}");
                    nextId = Body(next).GetProperty("checkId").GetGuid();
                    await WaitForCompletion(fileStore, nextId, nextId);
                    Assert.IsTrue(IoFile.Exists(legacyReportPath));
                    CollectionAssert.AreEqual(new[] { nextId, checkId }, (await GetRunsAsync(client))
                        .Select(run => run.GetProperty("checkId").GetGuid()).ToArray());
                }
                finally { use.Dispose(); }
                Assert.IsNull(fileStore.Read(checkId, checkId));
                var remaining = (await GetRunsAsync(client)).Single();
                Assert.AreEqual(nextId, remaining.GetProperty("checkId").GetGuid());
                Assert.AreEqual(0L, remaining.GetProperty("differences").GetInt64());
                Assert.AreEqual(0, remaining.GetProperty("repairs").GetArrayLength());

                var emptyDownload = await RequestAsync(client, HttpMethods.Get, Route + "GetReport", $"?checkId={nextId:D}");
                Assert.AreEqual(200, emptyDownload.StatusCode, emptyDownload.Text);
                Assert.AreEqual(CsvHeader + "\r\n", emptyDownload.Text);

                var emptyRepair = await RequestAsync(client, HttpMethods.Post, Route + "Repair",
                    body: $$"""{"checkId":"{{nextId:D}}","kinds":"All"}""");
                Assert.AreEqual(202, emptyRepair.StatusCode, emptyRepair.Text);
                var emptyRepairId = Body(emptyRepair).GetProperty("repairId").GetGuid();
                await WaitForCompletion(fileStore, nextId, emptyRepairId);
                var emptyStatus = await RequestAsync(client, HttpMethods.Get, Route + "GetReport",
                    $"?checkId={nextId:D}&view=status&repairId={emptyRepairId:D}");
                Assert.AreEqual(200, emptyStatus.StatusCode, emptyStatus.Text);
                Assert.AreEqual(0, Body(emptyStatus).GetProperty("summary").GetProperty("selectedDifferences").GetInt32());
                Assert.AreEqual(0L, Body(emptyStatus).GetProperty("selectedDifferences").GetInt64());
                Assert.AreEqual(0, (await GetDifferenceTypesAsync(client, nextId)).Length);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        });
    }

    private static async System.Threading.Tasks.Task<JsonElement[]> GetDifferenceTypesAsync(HttpClient client, Guid checkId) =>
        (await GetReportStatisticsAsync(client, checkId)).GetProperty("types").EnumerateArray().ToArray();

    private static async System.Threading.Tasks.Task<JsonElement> GetReportStatisticsAsync(HttpClient client, Guid checkId)
    {
        var response = await RequestAsync(client, HttpMethods.Get, Route + "GetReport", $"?checkId={checkId:D}&view=types");
        Assert.AreEqual(200, response.StatusCode, response.Text);
        return Body(response);
    }

    private static async System.Threading.Tasks.Task<JsonElement[]> GetRunsAsync(HttpClient client)
    {
        var response = await RequestAsync(client, HttpMethods.Get, Route + "GetRuns");
        Assert.AreEqual(200, response.StatusCode, response.Text);
        Assert.AreEqual("no-store", response.Headers.CacheControl.ToString());
        return Body(response).GetProperty("checks").EnumerateArray().ToArray();
    }

    private static void AssertListedRunState(JsonElement listed, IntegrityRun saved)
    {
        Assert.AreEqual(saved.Status, listed.GetProperty("status").GetString());
        Assert.IsFalse(listed.TryGetProperty("finishedAtUtc", out _));
        Assert.AreEqual(saved.StartedAtUtc!.Value, listed.GetProperty("startedAtUtc").GetDateTimeOffset());
        Assert.AreEqual(saved.DurationMs!.Value, listed.GetProperty("durationMs").GetInt64());
    }

    private static TestServer CreateIntegrityServer(string root, Action<IServiceCollection> configure, bool apiOnly = false) =>
        CreateServer(Providers.Instance.Services.GetRequiredService<IApiKeyManager>(), "/portal", services =>
        {
            services.AddSingleton<IWebHostEnvironment>(new WebEnvironment { ContentRootPath = root });
            services.AddSingleton(Providers.Instance.DataStore);
            services.AddSingleton(Providers.Instance.IndexManager);
            configure(services);
        }, apiOnly: apiOnly);

    private static async System.Threading.Tasks.Task<HttpClient> CreateIntegrityClientAsync(TestServer server)
    {
        var key = await server.Services.GetRequiredService<IApiKeyManager>()
            .CreateApiKeyAsync(User.Administrator.Id, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);
        var client = CreateClient(server);
        client.DefaultRequestHeaders.Add("apikey", key.Value);
        return client;
    }

    private static async System.Threading.Tasks.Task<IntegrityResponse> RequestAsync(HttpClient client, string method,
        string path, string? query = null, string? body = null, Action<HttpRequestMessage>? setup = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path + query);
        if (body != null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        setup?.Invoke(request);
        using var response = await client.SendAsync(request);
        return new((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers,
            response.Content.Headers);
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

    private static JsonElement Body(IntegrityResponse response)
    {
        using var doc = JsonDocument.Parse(response.Text);
        return doc.RootElement.Clone();
    }

    private sealed record IntegrityResponse(int StatusCode, string Text, HttpResponseHeaders Headers,
        HttpContentHeaders ContentHeaders);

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
        public bool RepairInvalidDocuments { get; set; }
        public string ProviderId => "batch-fake";
        public int RepairFormatVersion => 1;
        public IndexIntegrityCapabilities GetCapabilities() =>
            new(true, true, "batch-test-index") { IsIndexRunning = Providers.Instance.IndexManager.Running };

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
                if (!RepairInvalidDocuments && id == 4)
                    document.Add(new IndexField(IndexFieldName.VersionId, "invalid", IndexingMode.NotAnalyzed,
                        IndexStoringMode.Yes, IndexTermVector.No));
                var invalid = !RepairInvalidDocuments && id is 3 or 5;
                return new IndexDocumentData(invalid ? null! : document, invalid && id == 3 ? "[" : null!)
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
        public IndexIntegrityCapabilities GetCapabilities() =>
            new(true, true, "test-index") { IsIndexRunning = Providers.Instance.IndexManager.Running };

        public System.Threading.Tasks.Task<IndexIntegrityCheckResult> CheckAsync(IndexIntegrityWork work,
            Action<Difference> report, CancellationToken cancellationToken)
        {
            var utc = DateTimeOffset.UtcNow;
            if (ReportDifferences)
            {
                report(new(DifferenceKind.DifferentVersionTimestamp, 43, NodeId: 22, Field: "VersionTimestamp",
                    Expected: 17L, Actual: 16L));
                report(new(DifferenceKind.InvalidField, 43, NodeId: 22, Field: "IsLastDraft", Actual: InvalidFieldValue)
                    { Index = new SavedIndexVersion(43, 0, default) { Path = "/Root/b" } });
                report(new(DifferenceKind.NotInIndex, 42, NodeId: 21)
                {
                    Database = new DatabaseVersion(42, 17, 21, 9_007_199_254_740_993, 42, 42, utc.UtcDateTime,
                        utc.UtcDateTime) { Path = FirstDifferencePath }
                });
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
