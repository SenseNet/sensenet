using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SenseNet.ApplicationModel;
using SenseNet.Configuration;
using SenseNet.ContentRepository.Search;
using SenseNet.ContentRepository.Search.Indexing.Integrity;
using SenseNet.OData.Operations.IndexIntegrity;
using SenseNet.Search.Indexing.Integrity;
using SenseNet.Services.Core.Security;
using RepositoryUser = SenseNet.ContentRepository.User;

namespace SenseNet.AdminPages.Areas.Admin.Controllers;

[Area("Admin")]
[Route(AdminPagesExtensions.IndexIntegrityPath)]
public sealed class IndexIntegrityController(IServiceProvider services, IAntiforgery antiforgery,
    IOptions<AntiforgeryOptions> antiforgeryOptions) : Controller
{
    private const string ReportRoute = "SenseNetAdminIndexIntegrityReport";
    private static readonly SemaphoreSlim IndexStartupLock = new(1, 1);
    private readonly IndexIntegrityFileStore? _files = services.GetService<IndexIntegrityFileStore>();

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        Response.Headers.CacheControl = "no-store";
        if (_files == null)
            context.Result = NotFound();
        else if (RepositoryUser.Current is not { Enabled: true } user ||
                 user.Id == Identifiers.VisitorUserId)
            context.Result = StatusCode(StatusCodes.Status403Forbidden);
    }

    public override void OnActionExecuted(ActionExecutedContext context)
    {
        if (context.Result is ForbidResult)
            context.Result = StatusCode(StatusCodes.Status403Forbidden);
    }

    [HttpPost("StartCheck")]
    public Task<IActionResult> StartCheck() => StartRunAsync(null, null);

    [HttpGet("GetRuns")]
    public IActionResult GetRuns() =>
        Json(new
        {
            checks = _files!.ListRuns().Select(run => new
            {
                checkId = run.Check.Id,
                status = run.Check.Status,
                startedAtUtc = run.Check.StartedAtUtc,
                durationMs = run.Check.DurationMs,
                differences = SummaryCount(run.Check, "differences"),
                repairs = run.Repairs.Select(repair => new
                {
                    repairId = repair.Id,
                    status = repair.Status,
                    startedAtUtc = repair.StartedAtUtc,
                    durationMs = repair.DurationMs,
                    repairMode = repair.RepairMode,
                    repairKinds = repair.RepairKinds,
                    selectionFilter = repair.SelectionFilter,
                    selectedKinds = repair.SelectedKinds,
                    subtreeRoots = repair.SubtreeRoots,
                    selectedDifferences = SelectedDifferences(repair),
                    repairedVersions = SummaryCount(repair, "repairedVersions")
                }).ToArray()
            }).ToArray()
        });

    [HttpPost("Repair")]
    public async Task<IActionResult> Repair([FromBody] RepairRequest? request)
    {
        if (!ModelState.IsValid || request == null)
            return Reject(StatusCodes.Status400BadRequest, "invalid_selection");
        if (!Guid.TryParse(request.CheckId, out var check))
            return Reject(StatusCodes.Status400BadRequest, "invalid_check_id");
        var (differenceIds, kinds) = (request.DifferenceIds, request.Kinds);
        var hasIds = differenceIds.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
        var hasKinds = kinds.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
        if (hasIds == hasKinds ||
            !hasIds && (request.SelectionFilter != null || request.SelectedKinds != null) ||
            request.SelectionFilter != null && request.SelectedKinds != null ||
            request.SubtreeRoots != null && (!hasIds || request.SelectionFilter != null || request.SelectedKinds != null ||
                request.SubtreeRoots.Length == 0))
            return Reject(StatusCodes.Status400BadRequest, "invalid_selection");

        if (hasIds)
        {
            if (differenceIds.ValueKind != JsonValueKind.Array || differenceIds.GetArrayLength() == 0)
                return Reject(StatusCodes.Status400BadRequest, "invalid_selection");
            var ids = new HashSet<long>();
            foreach (var value in differenceIds.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var id) || id <= 0)
                    return Reject(StatusCodes.Status400BadRequest, "invalid_selection");
                ids.Add(id);
            }
            string? selectionFilter = null;
            if (request.SelectionFilter != null)
            {
                if (string.Equals(request.SelectionFilter, "All", StringComparison.OrdinalIgnoreCase))
                    selectionFilter = "All";
                else if (TryParseKind(request.SelectionFilter, out var filterKind))
                    selectionFilter = filterKind.ToString();
                else
                    return Reject(StatusCodes.Status400BadRequest, "invalid_selection");
            }

            string[]? selectedKindNames = null;
            if (request.SelectedKinds != null)
            {
                if (request.SelectedKinds.Length == 0)
                    return Reject(StatusCodes.Status400BadRequest, "invalid_selection");
                var selectionKinds = new SortedSet<DifferenceKind>();
                foreach (var name in request.SelectedKinds)
                {
                    if (!TryParseKind(name, out var kind))
                        return Reject(StatusCodes.Status400BadRequest, "invalid_selection");
                    selectionKinds.Add(kind);
                }
                selectedKindNames = selectionKinds.Select(kind => kind.ToString()).ToArray();
            }
            return await StartRunAsync(check, new(ids.Order().ToArray(), null), selectionFilter, selectedKindNames,
                request.SubtreeRoots?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }

        var keyword = kinds.ValueKind switch
        {
            JsonValueKind.String => kinds.GetString(),
            JsonValueKind.Array when kinds.GetArrayLength() == 1 && kinds[0].ValueKind == JsonValueKind.String =>
                kinds[0].GetString(),
            _ => null
        };
        if (string.Equals(keyword, nameof(IntegritySelectionRequest.All), StringComparison.OrdinalIgnoreCase))
            return await StartRunAsync(check, IntegritySelectionRequest.All);

        if (kinds.ValueKind != JsonValueKind.Array || kinds.GetArrayLength() == 0)
            return Reject(StatusCodes.Status400BadRequest, "invalid_selection");

        var selectedKinds = new HashSet<DifferenceKind>();
        foreach (var value in kinds.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || !TryParseKind(value.GetString(), out var kind))
                return Reject(StatusCodes.Status400BadRequest, "invalid_selection");
            selectedKinds.Add(kind);
        }
        return await StartRunAsync(check, new(null, selectedKinds.Order().ToArray()));
    }

    private static bool TryParseKind(string? name, out DifferenceKind kind) =>
        Enum.TryParse(name, true, out kind) && Enum.IsDefined(kind) &&
        string.Equals(name, kind.ToString(), StringComparison.OrdinalIgnoreCase);

    [HttpGet("GetReport", Name = ReportRoute)]
    public async Task<IActionResult> GetReport(string? checkId, string? view = null,
        string? repairId = null)
    {
        if (!Guid.TryParse(checkId, out var check))
            return Reject(StatusCodes.Status400BadRequest, "invalid_check_id");

        var id = check;
        if (repairId != null && (!Guid.TryParse(repairId, out id) || id == check || view != "status"))
            return Reject(StatusCodes.Status400BadRequest, "invalid_repair_id");

        var files = _files!;
        var run = files.Read(check, id);
        if (run == null)
            return Reject(StatusCodes.Status404NotFound, "run_not_found");

        if (view == "status")
            return Json(State(run));
        if (run.Active)
        {
            Response.Headers.RetryAfter = "3";
            return new JsonResult(State(run)) { StatusCode = StatusCodes.Status202Accepted };
        }
        if (run.Status != "completed")
            return Reject(StatusCodes.Status409Conflict, "report_not_ready");

        var lease = files.OpenReport(check);
        if (lease == null)
            return Reject(StatusCodes.Status404NotFound, "report_not_found");

        if (view == "types")
        {
            using var report = lease;
            var statistics = await files.GetReportStatisticsAsync(run, report, HttpContext.RequestAborted)
                .ConfigureAwait(false);
            return Json(new
            {
                types = statistics.Types.Select(item => new { kind = item.Kind, found = item.Found, repaired = item.Repaired })
                    .ToArray(),
                repairedVersions = statistics.RepairedVersions
            });
        }

        var (contentType, fileName) = lease.IsCsv
            ? ("text/csv; charset=utf-8", IndexIntegrityFileStore.ReportFileName)
            : ("application/x-ndjson", IndexIntegrityFileStore.JsonReportFileName);
        Response.RegisterForDispose(lease);
        return File(lease.Stream, contentType, fileName);
    }

    private async Task<IActionResult> StartRunAsync(Guid? checkId, IntegritySelectionRequest? selection,
        string? selectionFilter = null, string[]? selectedKinds = null, string?[]? subtreeRoots = null)
    {
        if (UsesCookieAuthentication())
        {
            var header = antiforgeryOptions.Value.HeaderName;
            if (header == null || string.IsNullOrEmpty(HttpContext.Request.Headers[header]) ||
                !await antiforgery.IsRequestValidAsync(HttpContext).ConfigureAwait(false))
                return Reject(StatusCodes.Status403Forbidden, "invalid_antiforgery_token");
        }

        var provider = services.GetRequiredService<IIndexIntegrityProvider>();
        var key = HttpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
        IndexIntegrityCapabilities capability;
        await IndexStartupLock.WaitAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        try
        {
            capability = provider.GetCapabilities();
            if (checkId.HasValue ? !capability.CanRepair : !capability.CanCheck)
                return Reject(StatusCodes.Status501NotImplemented, "unsupported_operation");
            if (key is { Length: > 200 } || key != null && string.IsNullOrWhiteSpace(key))
                return Reject(StatusCodes.Status400BadRequest, "invalid_idempotency_key");

            if (!capability.IsIndexRunning)
            {
                try
                {
                    var indexManager = services.GetRequiredService<IIndexManager>();
                    await indexManager.StartForMaintenanceAsync(TextWriter.Null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    services.GetRequiredService<ILogger<IndexIntegrityController>>()
                        .LogError(error, "Unable to start indexing for Index Integrity.");
                    return Reject(StatusCodes.Status503ServiceUnavailable, "index_start_failed");
                }

                capability = provider.GetCapabilities();
                if (!capability.IsIndexRunning)
                    return Reject(StatusCodes.Status503ServiceUnavailable, "index_start_failed");
            }
        }
        finally
        {
            IndexStartupLock.Release();
        }

        var id = Guid.NewGuid();
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { checkId, selection }, IndexIntegrityFileStore.Json)));
        var reserved = _files!.Reserve(new(checkId ?? id, id, capability.SourceId, provider.ProviderId,
            provider.RepairFormatVersion, RepositoryUser.LoggedInUser.Id, key, fingerprint,
            services.GetRequiredService<TimeProvider>().GetUtcNow())
        {
            RepairMode = selection switch
            {
                null => null,
                { SelectsAll: true } => "all",
                { DifferenceIds: not null } => "differenceIds",
                _ => "kinds"
            },
            RepairKinds = selection?.Kinds?.Select(kind => kind.ToString()).ToArray(),
            SelectionFilter = selectionFilter,
            SelectedKinds = selectedKinds,
            SubtreeRoots = subtreeRoots,
            RequestedDifferenceCount = selection?.DifferenceIds?.LongLength
        });
        if (reserved.Run == null)
            return Reject(reserved.Error == "check_not_found" ? StatusCodes.Status404NotFound :
                StatusCodes.Status409Conflict, reserved.Error!);

        var run = reserved.Run;
        Response.Headers.Location = Url.RouteUrl(ReportRoute, new
        {
            checkId = run.CheckId.ToString("D"),
            view = "status",
            repairId = run.IsRepair ? run.Id.ToString("D") : null
        });
        var result = new JsonResult(State(run))
        {
            StatusCode = run.Active ? StatusCodes.Status202Accepted : StatusCodes.Status200OK
        };
        if (reserved.Created)
            services.GetRequiredService<IndexIntegrityWorker>().Enqueue(run, selection);
        return result;
    }

    private bool UsesCookieAuthentication()
    {
        var request = HttpContext.Request;
        var authorization = request.Headers.Authorization.ToString();
        // The sensenet JWT cookie reader copies the cookie verbatim to the Authorization header.
        if (request.Cookies.TryGetValue(".sn.auth", out var jwtCookie) && jwtCookie == authorization)
            return true;
        if (HttpContext.User.Identity?.IsAuthenticated == true)
            return !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
        return ApiKeyCookieMiddleware.UsesCookie(HttpContext);
    }

    private static object State(IntegrityRun run) => new
    {
        checkId = run.CheckId,
        repairId = run.IsRepair ? run.Id : (Guid?)null,
        status = run.Status,
        queuedAtUtc = run.QueuedAtUtc,
        startedAtUtc = run.StartedAtUtc,
        finishedAtUtc = run.FinishedAtUtc,
        durationMs = run.DurationMs,
        repairMode = run.RepairMode,
        repairKinds = run.RepairKinds,
        selectionFilter = run.SelectionFilter,
        selectedKinds = run.SelectedKinds,
        subtreeRoots = run.SubtreeRoots,
        selectedDifferences = SelectedDifferences(run),
        error = run.Error,
        summary = run.Summary
    };

    private static long? SelectedDifferences(IntegrityRun run) =>
        SummaryCount(run, "selectedDifferences") ?? run.RequestedDifferenceCount;

    private static long? SummaryCount(IntegrityRun run, string propertyName) =>
        run.Summary is { ValueKind: JsonValueKind.Object } summary &&
        summary.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count)
            ? count
            : null;

    private static IActionResult Reject(int status, string error) =>
        new JsonResult(new { error }) { StatusCode = status };

    public sealed record RepairRequest(string? CheckId, JsonElement DifferenceIds, JsonElement Kinds,
        string? SelectionFilter = null, string[]? SelectedKinds = null, string?[]? SubtreeRoots = null);
}
