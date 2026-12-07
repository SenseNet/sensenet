#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SenseNet.ContentRepository.Search.Indexing.Integrity;
using SenseNet.Search.Indexing.Integrity;

namespace SenseNet.OData.Operations.IndexIntegrity;

internal sealed class IndexIntegrityWorker(IndexIntegrityFileStore files, IIndexIntegrityProvider provider,
    IndexIntegrityOptions options, TimeProvider clock, ILogger<IndexIntegrityWorker> logger) : BackgroundService
{
    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>(new UnboundedChannelOptions
    {
        SingleReader = true
    });

    public void Enqueue(IntegrityRun run, IntegritySelectionRequest? selection)
    {
        if (!_queue.Writer.TryWrite(new(run, selection)))
            throw new InvalidOperationException("The integrity worker is unavailable.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        files.Recover();
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
                await ExecuteJobAsync(job, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { files.Recover(); }
    }

    private async Task ExecuteJobAsync(Job job, CancellationToken stoppingToken)
    {
        var run = job.Run;
        var timestamp = clock.GetTimestamp();
        run.StartedAtUtc = clock.GetUtcNow();
        run.Status = "running";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(options.Timeout);
        try
        {
            files.Save(run);
            var capabilities = provider.GetCapabilities();
            if (run.ProviderId != provider.ProviderId || run.RepairFormatVersion != provider.RepairFormatVersion ||
                run.SourceId != capabilities.SourceId || (run.IsRepair ? !capabilities.CanRepair : !capabilities.CanCheck))
                throw new InvalidDataException("The integrity provider or source changed before the run started.");
            if (!run.IsRepair)
                files.CleanPreviousChecks(run);
            var scratch = files.ScratchPath(run.CheckId);
            Directory.CreateDirectory(scratch);
            var work = new IndexIntegrityWork(scratch, () => files.CheckCapacity(run.CheckId));
            work.CheckCapacity();
            logger.LogInformation("Index integrity run {RunId} started by user {UserId}. Repair: {IsRepair}",
                run.Id, run.UserId, run.IsRepair);
            if (job.Selection == null)
                await CheckAsync(run, work, timestamp, timeout.Token).ConfigureAwait(false);
            else
                await RepairAsync(run, work, job.Selection, timeout.Token).ConfigureAwait(false);
            run.Status = "completed";
        }
        catch (InvalidIntegritySelectionException)
        {
            run.Status = "failed";
            run.Error = "invalid_selection";
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            run.Status = stoppingToken.IsCancellationRequested ? "interrupted" : "failed";
            run.Error = stoppingToken.IsCancellationRequested ? "interrupted" : "timeout";
        }
        catch (Exception error)
        {
            run.Status = "failed";
            run.Error = error is InvalidDataException ? "invalid_data" : "run_failed";
            logger.LogError(error, "Index integrity run {RunId} failed.", run.Id);
        }
        finally
        {
            run.FinishedAtUtc ??= clock.GetUtcNow();
            run.DurationMs ??= (long)clock.GetElapsedTime(timestamp).TotalMilliseconds;
            files.DeleteScratch(run.CheckId);
            try { files.Save(run); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogError(error, "Unable to save the final state of index integrity run {RunId}.", run.Id);
            }
            logger.LogInformation("Index integrity run {RunId} ended with {RunStatus}.", run.Id, run.Status);
        }
    }

    private async Task CheckAsync(IntegrityRun run, IndexIntegrityWork work, long timestamp, CancellationToken cancel)
    {
        var partial = Path.Combine(work.ScratchDirectory, "comparison.partial");
        var summaryPartial = Path.Combine(work.ScratchDirectory, "summary.partial");
        JsonElement summary;
        using (var writer = new IndexIntegrityReportWriter(partial, work.CheckCapacity))
        {
            var result = await provider.CheckAsync(work, writer.Write, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            run.FinishedAtUtc = clock.GetUtcNow();
            run.DurationMs = (long)clock.GetElapsedTime(timestamp).TotalMilliseconds;
            summary = writer.Finish(result, run, summaryPartial);
        }
        run.ReportLength = new FileInfo(partial).Length;
        cancel.ThrowIfCancellationRequested();
        File.Move(partial, files.ReportPath(run.CheckId));
        File.Move(summaryPartial, files.SummaryPath(run.CheckId));
        run.Summary = summary;
    }

    private async Task RepairAsync(IntegrityRun run, IndexIntegrityWork work,
        IntegritySelectionRequest selection, CancellationToken cancel)
    {
        var check = files.Read(run.CheckId, run.CheckId) ?? throw new InvalidDataException("Missing check state.");
        using var report = files.OpenReport(run.CheckId) ?? throw new InvalidDataException("Missing integrity report.");
        var versionProvider = provider as IIndexIntegrityVersionRepairProvider;
        var versionIds = new HashSet<int>();
        var repairKinds = selection.DifferenceIds != null ? new HashSet<DifferenceKind>() : null;
        var selectedCount = await IndexIntegrityReportWriter.ValidateSelectionAsync(report.Stream, check, selection,
            cancel, item =>
            {
                repairKinds?.Add(item.Kind);
                if (versionProvider != null && item.RepairVersionId is int id)
                    versionIds.Add(id);
            })
            .ConfigureAwait(false);
        if (repairKinds != null)
            run.RepairKinds = repairKinds.Order().Select(kind => kind.ToString()).ToArray();
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var repairedVersions = new HashSet<int>();
        var committedVersions = 0;
        using var results = new StreamWriter(File.Open(files.RepairPath(run), FileMode.CreateNew, FileAccess.Write,
            FileShare.Read));
        run.Summary = SummarizeRepair(selectedCount, 0, counts);
        files.Save(run);
        if (selectedCount == 0)
            return;

        Action<IndexIntegrityRepairItem> writeResult = item =>
        {
            counts[item.Status] = counts.GetValueOrDefault(item.Status) + 1;
            if (versionProvider == null && item.Status == "repaired" && item.VersionId is int versionId)
                repairedVersions.Add(versionId);
            results.WriteLine(JsonSerializer.Serialize(item, IndexIntegrityFileStore.Json));
            results.Flush();
            if ((counts[item.Status] & 255) == 0)
                work.CheckCapacity();
        };

        try
        {
            if (versionProvider != null)
            {
                using var versionStream = File.Open(files.RepairedVersionsPath(run), FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read);
                using var versionLog = new BinaryWriter(versionStream);
                var versionResults = new Dictionary<int, string>();
                foreach (var batch in versionIds.Chunk(IndexIntegrityRepairService.BatchSize))
                {
                    cancel.ThrowIfCancellationRequested();
                    var batchResults = await versionProvider.RepairVersionsAsync(work, batch, cancel).ConfigureAwait(false);
                    foreach (var (id, status) in batchResults)
                    {
                        versionResults.Add(id, status);
                        if (status == "repaired")
                        {
                            versionLog.Write(id);
                            committedVersions++;
                        }
                    }
                    versionStream.Flush(flushToDisk: true);
                    run.Summary = SummarizeRepair(selectedCount, committedVersions, counts);
                    files.Save(run);
                }

                await foreach (var item in IndexIntegrityReportWriter.ReadSelectionAsync(report.Stream, check, selection, cancel)
                    .ConfigureAwait(false))
                    writeResult(IndexIntegrityRepairService.GetResult(item, versionResults));
                return;
            }

            await foreach (var item in IndexIntegrityReportWriter.ReadSelectionAsync(report.Stream, check, selection, cancel)
                .ConfigureAwait(false))
            {
                if (item.RepairVersionId is int versionId && repairedVersions.Contains(versionId))
                    writeResult(new(item.DifferenceId, versionId, "already_repaired"));
                else
                    await provider.RepairAsync(work, [item], writeResult, cancel).ConfigureAwait(false);
            }
        }
        finally
        {
            run.Summary = SummarizeRepair(selectedCount,
                versionProvider == null ? repairedVersions.Count : committedVersions, counts);
        }
    }

    internal static JsonElement SummarizeRepair(long selected, int repairedVersions,
        Dictionary<string, long> counts) => JsonSerializer.SerializeToElement(new
    {
        selectedDifferences = selected,
        repairedVersions,
        countsByStatus = counts
    }, IndexIntegrityFileStore.Json);

    private sealed record Job(IntegrityRun Run, IntegritySelectionRequest? Selection);
}
