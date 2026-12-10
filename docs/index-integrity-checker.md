# Index integrity checker

The SQL LocalAuth and TokenAuth webapps can compare their SQL Server repository with their local Lucene 2.9 index. The default provider reads a committed index snapshot in the application instance that owns the index. SQL Server must allow snapshot isolation for the check. Keep the index files on a filesystem supported by the local Lucene engine.

Enable the checker in the host configuration and restart the webapp.

```json
{
  "sensenet": {
    "indexIntegrity": {
      "enabled": true,
      "keepPreviousChecks": false
    }
  }
}
```

The host selects the provider at startup. A custom host with sensenet authentication references `SenseNet.AdminPages` and calls `AddSenseNetIndexIntegrityChecker<TProvider>` with its `sensenet:indexIntegrity` configuration section. Call `AddSenseNetIndexIntegrityApi` and `MapSenseNetIndexIntegrityApi` to register the MVC endpoints. A host that already calls `AddSenseNetAdminPages` and `MapSenseNetAdminPages` includes the API. The provider implements `IIndexIntegrityProvider` and declares whether it supports checking and repair.

## Admin pages during partial repository startup

- **Sign-in.** In the SQL LocalAuth host, the `/admin/login` fallback reads the user and API key directly from SQL. It needs a reachable repository database, an enabled user listed by repository path in `sensenet:authentication:AdminPagesUsers`, and an existing, unexpired API key for that user. The fallback itself can read these records before the sensenet storage schema has loaded.
- **Index integrity check.** In addition to SQL and index access, a new check with the default provider needs the sensenet storage schema and content type definitions to load successfully. The checker uses them to identify content types excluded from indexing. They can load on demand during a check.

## Admin endpoints

The MVC operations under `/admin/index-integrity` are available to sensenet administrators. For cookie-authenticated POST requests, send the host's antiforgery token in its configured request header (`RequestVerificationToken` by default).

| Request | Result |
| --- | --- |
| `POST /admin/index-integrity/StartCheck` | Queues a full check. Send an empty body or `{}`. The response includes the check ID and a `Location` header for status polling. |
| `GET /admin/index-integrity/GetRuns` | Lists retained checks and their repairs, newest first. Each check includes `checkId`, status, start time, duration, and a `repairs` array with the same details for each `repairId`. |
| `GET /admin/index-integrity/GetReport?checkId={checkId}` | Downloads the completed comparison report. Add `&view=status` for JSON status and `&repairId={repairId}` for repair status. An unfinished download returns `202` with `Retry-After`. |
| `GET /admin/index-integrity/GetReport?checkId={checkId}&view=types` | Lists the types found in the report, their distinct repaired differences, and the number of unique versions recorded as repaired across the check's finished runs. |
| `POST /admin/index-integrity/Repair` | Queues a repair for `{"checkId":"{checkId}","differenceIds":[1,5]}` or `{"checkId":"{checkId}","kinds":["NotInIndex"]}`. The `Location` header includes the repair ID. |

Send `{"checkId":"{checkId}","kinds":"All"}` to select every difference in the report. The keyword is case-insensitive and can also be the sole value in the `kinds` array. An empty report completes with zero selected differences.

`GetRuns` returns `status`, `startedAtUtc` in UTC, and `durationMs` in milliseconds for each check and repair. The start time is `null` until the run starts. Duration is recorded when a started run ends. Each check includes the original `differences` count once the report is available. A check without repairs has an empty `repairs` array.

`GetRuns` and the repair status include `repairMode` (`differenceIds`, `kinds`, or `all`) and `repairKinds` when specific kinds are known. Repairs created before selection metadata was recorded have no mode or kinds.

The admin UI filters individual differences by a case-insensitive substring of their repository Path. It submits the selected `differenceIds` across pages. Selections made in the type table also send `selectedKinds` for the repair history. Earlier selections may have a `selectionFilter` containing a type name or `All`.

The repair entry also includes `selectedDifferences`. It is available on submission for an explicit list of IDs and after validation for selections by kind or for the whole report. `GetRuns` includes the saved `repairedVersions` count for each repair, including committed versions from a repair that failed or was interrupted.

The POSTs accept an optional `Idempotency-Key` while the original run is retained. An active integrity run for the same index or an incompatible repair report returns `409`. A provider that lacks the requested operation returns `501`. Use explicit difference IDs for a selection made in a filtered report view.

## Report and storage

Schema version 4 writes `comparison.csv` in UTF-8 with comma-separated columns and one record per detected difference. The report uses the SQL Path when available and falls back to the stored Lucene Path. Rows are ordered by Path without regard to case, with missing paths at the end. The file includes the header even when there are no differences. Missing values are empty cells. The check summary is saved as `summary.json` in the same directory and is also available in the `summary` property of `GetReport?checkId={checkId}&view=status`. Retained reports from schema versions 1 through 3 remain available for download and for compatible repair-capable providers.

```csv
differenceId,kind,versionId,nodeId,field,expected,actual,repairableByVersionId,nodeModificationDateUtc,versionModificationDateUtc,sqlNodeTimestamp,sqlVersionTimestamp,indexNodeTimestamp,indexVersionTimestamp,path
```

The node and version modification dates, when available, are recorded as UTC. The row versions are decimal strings so a browser can preserve their full precision. The summary records the start, end and duration of the check and its SQL, Lucene and comparison phases. SQL and Lucene snapshots are independently captured, so live indexing can produce transient differences.

For example, with a 40-second allowance, the client compares the later available SQL modification date with the check start minus 40 seconds. A date at or after the boundary marks the difference as uncertain. A row with no SQL modification date has unknown timing. This classification is a client-side interpretation of the report.

Files are stored under the webapp content root in `App_Data/index-integrity-check/`. An accepted new check removes earlier closed checks for the same index before exporting. Active downloads finish before cleanup. Set `keepPreviousChecks` to retain previous reports for the configured `retention` (seven days by default). Expired history is cleaned on startup and when another check runs. Options also include `timeout`, `maxRunBytes`, `maxTotalBytes` and `minimumFreeBytes`. Mount this folder on a persistent volume for access across restarts.

## Repair behavior

Retained repair runs remain available through `GetRuns` and `GetReport?view=status`. Each run keeps its status and JSONL results under its own `repairId` for as long as its check is retained.

The default provider repairs each selected, identifiable `VersionId` once. It reads the current SQL documents in batches of up to 128 versions. The writer upserts valid documents and deletes versions that are absent from SQL or excluded from indexing. An indexable version with a missing or malformed source document receives `invalid_source_document`. The writer commits each batch of updates once and preserves the indexing activity checkpoint.

The worker validates the report and selection before the first write. It saves the committed version IDs and count after each batch, then streams the report again to write an outcome for each selected difference. The first repairable difference for a successfully repaired version receives `repaired`. Later repairable differences for that version receive `already_repaired`. The check-wide version total includes the recorded IDs from batches that committed before a repair stopped or failed. Repair requires the saved provider identifier and repair format version to match the active provider.

When a provider repairs a running index, a repository write can occur after it reads the SQL source. For example, a repair can add a version to Lucene after SQL has deleted that version, while the deletion is still pending in the indexing queue. The index can remain stale if normal indexing fails to apply the deletion.

## Building across the two repositories

The SQL webapps use `SenseNet.Search.Lucene29.Local` 7.6.0-alpha-1.5 for Path export and repair. Before the packages are published, add a local NuGet source and build `SenseNet.Search` 2.6.0-alpha-1.5 into it. Restore and build the Lucene Local project in `sn-search-lucene29` with the same source, then build the webapp with those packages.
