const statuses = {
    queued: "Queued",
    running: "Running",
    completed: "Completed",
    failed: "Failed",
    interrupted: "Interrupted"
};
const errors = {
    index_busy: "Another index integrity operation is active. Refresh to see its status.",
    unsupported_operation: "The current index provider does not support this operation.",
    incompatible_provider: "The current index provider cannot repair this report.",
    invalid_antiforgery_token: "Reload the page to renew your sign-in token.",
    invalid_selection: "The server could not use this selection.",
    report_not_ready: "The comparison report is not ready.",
    report_not_found: "The comparison report is no longer available.",
    check_not_found: "This check is no longer available.",
    run_not_found: "This run is no longer available.",
    timeout: "The operation timed out.",
    interrupted: "The operation was interrupted. Earlier writes may have been committed.",
    run_failed: "The operation failed. Earlier repair writes may have been committed.",
    invalid_data: "The server could not process the report data."
};

const isActive = run => run?.status === "queued" || run?.status === "running";

function currentRun(checks) {
    const check = checks.find(item => isActive(item) || item.repairs.some(isActive)) ?? checks[0];
    const repair = check && !isActive(check) ? check.repairs.find(isActive) ?? check.repairs[0] : null;
    return { check, repair };
}

async function request(url, options) {
    const response = await fetch(url, options);
    if (!response.ok) {
        const body = await response.json().catch(() => null);
        const error = body?.error;
        const message = errors[error] ?? (response.status === 401 || response.status === 403
            ? "Sign in as an administrator to use Index Integrity."
            : `Index Integrity request failed (HTTP ${response.status}).`);
        throw Object.assign(new Error(message), { status: response.status, code: error });
    }
    return response;
}

const padTwo = value => String(value).padStart(2, "0");

function dateLabel(date) {
    const year = String(date.getFullYear()).padStart(4, "0");
    const day = [year, padTwo(date.getMonth() + 1), padTwo(date.getDate())].join("-");
    const time = [date.getHours(), date.getMinutes(), date.getSeconds()].map(padTwo).join(":");
    return `${day} ${time}`;
}

function durationLabel(run) {
    const durationMs = run?.durationMs ?? (run?.status === "running" && run.startedAtUtc
        ? Math.max(0, Date.now() - Date.parse(run.startedAtUtc))
        : null);
    if (durationMs === null) return "—";
    const seconds = Math.floor(durationMs / 1000);
    return [Math.floor(seconds / 3600), Math.floor(seconds / 60) % 60, seconds % 60].map(padTwo).join(":");
}

const ageUnits = [
    { name: "day", seconds: 86400 },
    { name: "hour", seconds: 3600 },
    { name: "minute", seconds: 60 },
    { name: "second", seconds: 1 }
];

function ageLabel(startedAt, now = Date.now()) {
    const elapsed = Math.floor((now - Date.parse(startedAt)) / 1000);
    const index = ageUnits.findIndex(unit => elapsed >= unit.seconds);
    if (index < 0) return "Just now";
    const first = ageUnits[index];
    const second = ageUnits[index + 1];
    const primary = countLabel(Math.floor(elapsed / first.seconds), first.name);
    const remainder = second ? Math.floor(elapsed % first.seconds / second.seconds) : 0;
    return remainder ? `${primary} and ${countLabel(remainder, second.name)} ago` : `${primary} ago`;
}

function setStartedAt(container, startedAt) {
    if (!startedAt) {
        container.textContent = "—";
        return;
    }
    if (container.firstElementChild?.dateTime === startedAt) return;
    const time = document.createElement("time");
    time.dateTime = startedAt;
    time.textContent = dateLabel(new Date(startedAt));
    const age = document.createElement("small");
    age.className = "integrity-age";
    age.textContent = ageLabel(startedAt);
    container.replaceChildren(time, age);
}

function repairTypeLabel(repair) {
    if (repair.repairMode === "all") return "All differences";
    if (repair.repairMode === "differenceIds") {
        return repair.repairKinds?.length ? `Selected differences · ${repair.repairKinds.join(", ")}` : "Selected differences";
    }
    return repair.repairKinds?.join(", ") || "—";
}

function showStatus(root, status, label) {
    const badge = root.querySelector("[data-status]");
    badge.textContent = label;
    badge.dataset.state = status ?? "";
}

async function showCard(card) {
    try {
        const response = await request(card.dataset.api + "GetRuns");
        const { check, repair } = currentRun((await response.json()).checks);
        const run = repair ?? check;
        const operation = repair ? "Repair" : "Check";
        showStatus(card, run?.status, run ? `${operation} · ${statuses[run.status]}` : "No checks yet");
        const date = check?.startedAtUtc ? new Date(check.startedAtUtc).toLocaleString() : "";
        card.querySelector("[data-detail]").textContent = date ? `Check started ${date}` : "";
    } catch (error) {
        showStatus(card, "failed", error.status === 404 ? "Unavailable" : "Status unavailable");
    }
}

async function* csvRows(chunks) {
    let row = [];
    let cell = "";
    let quoted = false;
    let afterQuote = false;
    let skipLineFeed = false;

    for await (const chunk of chunks) {
        for (const char of chunk) {
            if (skipLineFeed) {
                skipLineFeed = false;
                if (char === "\n") continue;
            }
            if (quoted) {
                if (char === '"') {
                    quoted = false;
                    afterQuote = true;
                } else {
                    cell += char;
                }
                continue;
            }
            if (afterQuote) {
                afterQuote = false;
                if (char === '"') {
                    cell += char;
                    quoted = true;
                    continue;
                }
            }
            if (char === '"') {
                quoted = true;
            } else if (char === ",") {
                row.push(cell);
                cell = "";
            } else if (char === "\r" || char === "\n") {
                row.push(cell);
                yield row;
                row = [];
                cell = "";
                skipLineFeed = char === "\r";
            } else {
                cell += char;
            }
        }
    }
    if (quoted) throw new Error("The comparison report contains an incomplete CSV record.");
    if (row.length || cell || afterQuote) yield [...row, cell];
}

async function* jsonRows(chunks) {
    let remainder = "";
    for await (const chunk of chunks) {
        const lines = (remainder + chunk).split("\n");
        remainder = lines.pop();
        for (const line of lines) {
            if (line.trim()) yield JSON.parse(line);
        }
    }
    if (remainder.trim()) yield JSON.parse(remainder);
}

async function readReport(response, removed) {
    const chunks = response.body.pipeThrough(new TextDecoderStream());
    const rows = [];
    const isCsv = response.headers.get("Content-Type")?.includes("text/csv");
    let columns;
    for await (const record of isCsv ? csvRows(chunks) : jsonRows(chunks)) {
        if (isCsv && !columns) {
            columns = record;
            if (!columns.includes("differenceId")) throw new Error("The comparison report has an invalid CSV header.");
            continue;
        }
        const row = isCsv ? Object.fromEntries(columns.map((name, index) => [name, record[index]])) : record;
        if (row.type === "summary") continue;
        const id = Number(row.differenceId);
        if (!Number.isSafeInteger(id) || id < 1) throw new Error("The comparison report has an invalid difference ID.");
        if (removed.has(id)) continue;
        rows.push({
            id,
            kind: row.kind,
            versionId: row.versionId,
            field: row.field,
            expected: row.expected,
            actual: row.actual,
            repairable: row.repairableByVersionId === true || row.repairableByVersionId === "true"
        });
    }
    return rows;
}

function displayValue(value) {
    if (value === null || value === undefined || value === "") return "—";
    return typeof value === "object" ? JSON.stringify(value) : String(value);
}

function countLabel(count, noun) {
    return `${count.toLocaleString()} ${noun}${count === 1 ? "" : "s"}`;
}

function openWorkspace(root) {
    const { api, user, tokenHeader, token } = root.dataset;
    const storagePrefix = `sensenet:index-integrity:v1:${api}:${user}:`;
    const reportKey = storagePrefix + "report";
    const repairPrefix = storagePrefix + "repair:";
    const memory = new Map();
    const control = name => root.querySelector(`[data-${name}]`);
    const startButton = control("start");
    const repairButton = control("repair");
    const refreshButton = control("refresh");
    const filter = control("filter");
    const prev = control("prev");
    const next = control("next");
    const selected = new Set();
    const pageSize = 25;
    let checkId;
    let checkRun;
    let repairRuns = [];
    let rows;
    let page = 0;
    let working = false;
    let ready = false;

    function read(key) {
        if (memory.has(key)) return memory.get(key);
        try {
            return JSON.parse(localStorage.getItem(key));
        } catch {
            return null;
        }
    }

    function save(key, value) {
        try {
            if (value === null) {
                localStorage.removeItem(key);
            } else {
                const serialized = JSON.stringify(value);
                try {
                    localStorage.setItem(key, serialized);
                } catch (error) {
                    if (key === reportKey || error.name !== "QuotaExceededError") throw error;
                    // The report can be downloaded again. Prefer keeping the repair selection.
                    save(reportKey, null);
                    localStorage.setItem(key, serialized);
                }
            }
            memory.delete(key);
        } catch {
            memory.set(key, value);
        }
    }

    function repairKeys() {
        let keys = [];
        try {
            keys = Object.keys(localStorage);
        } catch {
            // The browser may block persistent storage.
        }
        return [...new Set([...keys, ...memory.keys()])].filter(key => key.startsWith(repairPrefix));
    }

    function attempts() {
        return repairKeys()
            .filter(key => key.startsWith(`${repairPrefix}${checkId}:`))
            .map(key => [key, read(key)])
            .filter(([, attempt]) => attempt);
    }

    async function get(operation, query) {
        const url = query ? `${api}${operation}?${new URLSearchParams(query)}` : api + operation;
        return request(url);
    }

    async function post(operation, body, key) {
        const headers = { "Content-Type": "application/json" };
        if (tokenHeader && token) headers[tokenHeader] = token;
        if (key) headers["Idempotency-Key"] = key;
        return (await request(api + operation, { method: "POST", headers, body: JSON.stringify(body) })).json();
    }

    async function getStatus(repairId) {
        const query = { checkId, view: "status" };
        if (repairId) query.repairId = repairId;
        return (await get("GetReport", query)).json();
    }

    function showError(message) {
        control("error").textContent = message;
        control("error").hidden = !message;
    }

    function updateControls() {
        startButton.disabled = working || !ready;
        refreshButton.disabled = working;
        control("editor").disabled = working || !ready;
        repairButton.disabled = !selected.size || working || !ready;
        repairButton.textContent = `Repair selected (${selected.size.toLocaleString()})`;
    }

    function renderHistory() {
        setStartedAt(control("check-started"), checkRun?.startedAtUtc);
        control("check-duration").textContent = durationLabel(checkRun);
        showStatus(root, checkRun?.status, checkRun ? statuses[checkRun.status] : "No checks yet");
        const body = document.createDocumentFragment();
        for (const repair of repairRuns) {
            const row = document.createElement("tr");
            const name = document.createElement("th");
            name.scope = "row";
            name.textContent = "Repair";
            row.append(name);
            setStartedAt(row.insertCell(), repair.startedAtUtc);
            row.insertCell().textContent = durationLabel(repair);
            const outcome = document.createElement("span");
            outcome.className = "integrity-badge";
            outcome.dataset.state = repair.status;
            outcome.textContent = statuses[repair.status];
            row.insertCell().append(outcome);
            row.insertCell().textContent = repairTypeLabel(repair);
            const count = repair.selectedDifferences ?? repair.summary?.selectedDifferences;
            row.insertCell().textContent = count?.toLocaleString() ?? "—";
            body.append(row);
        }
        control("repair-rows").replaceChildren(body);
    }

    function renderRun(run) {
        if (run?.repairId) {
            const index = repairRuns.findIndex(repair => repair.repairId === run.repairId);
            if (index < 0) repairRuns.unshift(run);
            else repairRuns[index] = { ...repairRuns[index], ...run };
        } else {
            checkRun = run;
        }
        renderHistory();
        const active = isActive(run);
        control("progress").hidden = !active;

        const result = control("result");
        const summary = run?.summary;
        const parts = [];
        if (run?.repairId && summary) {
            parts.push(`${countLabel(summary.repairedVersions, "version")} repaired`);
            if (!active) {
                for (const [status, count] of Object.entries(summary.countsByStatus ?? {})) {
                    parts.push(`${status.replaceAll("_", " ")} (${count.toLocaleString()})`);
                }
            }
        }
        result.textContent = parts.join(" · ");
        result.hidden = !parts.length;
        if (run?.status === "failed" || run?.status === "interrupted") {
            showError(errors[run.error ?? run.status] ?? "The operation failed.");
        }
    }

    function renderRows() {
        const visible = filter.value ? rows.filter(row => row.kind === filter.value) : rows;
        const totalPages = Math.max(1, Math.ceil(visible.length / pageSize));
        page = Math.min(page, totalPages - 1);
        const fragment = document.createDocumentFragment();
        for (const row of visible.slice(page * pageSize, (page + 1) * pageSize)) {
            const tr = document.createElement("tr");
            const checkbox = document.createElement("input");
            checkbox.type = "checkbox";
            checkbox.disabled = !row.repairable;
            checkbox.checked = selected.has(row.id);
            checkbox.setAttribute("aria-label", `Select difference ${row.id}`);
            checkbox.addEventListener("change", () => {
                if (checkbox.checked) selected.add(row.id);
                else selected.delete(row.id);
                updateControls();
            });
            tr.insertCell().append(checkbox);
            for (const value of [row.kind, row.versionId, row.field, row.expected, row.actual]) {
                tr.insertCell().textContent = displayValue(value);
            }
            fragment.append(tr);
        }
        control("rows").replaceChildren(fragment);
        control("count").textContent = rows.length.toLocaleString();
        control("empty").textContent = rows.length ? "No differences match this type." : "No differences remain.";
        control("empty").hidden = visible.length > 0;
        control("table").hidden = !visible.length;
        control("selection-tools").hidden = !rows.length;
        control("pagination").hidden = totalPages === 1;
        control("page-number").textContent = `Page ${page + 1} of ${totalPages}`;
        prev.disabled = page === 0;
        next.disabled = page + 1 >= totalPages;
        updateControls();
    }

    function useCheck(id) {
        if (checkId === id) return;
        checkId = id;
        checkRun = null;
        repairRuns = [];
        rows = null;
        selected.clear();
        page = 0;
        filter.value = "";
        control("report").hidden = true;
    }

    async function showReport() {
        const removed = new Set(attempts().flatMap(([, attempt]) => attempt.completed ? attempt.ids : []));
        const cached = read(reportKey);
        if (rows || cached?.checkId === checkId) {
            rows = (rows ?? cached.rows).filter(row => !removed.has(row.id));
        } else {
            const report = await get("GetReport", { checkId });
            if (report.status !== 200) throw new Error("The comparison report is not ready.");
            rows = await readReport(report, removed);
        }
        for (const id of removed) selected.delete(id);
        save(reportKey, { checkId, rows });
        const type = filter.value;
        const kinds = [...new Set(rows.map(row => row.kind))].sort();
        filter.replaceChildren(new Option("All types", ""), ...kinds.map(kind => new Option(kind, kind)));
        filter.value = kinds.includes(type) ? type : "";
        control("report").hidden = false;
        renderRows();
    }

    function finishRepair(run, key, attempt) {
        if (run.status === "completed") {
            save(key, { ids: attempt.ids, completed: true });
        } else if (run.status === "failed" || run.status === "interrupted") {
            save(key, null);
            for (const id of attempt.ids) selected.add(id);
        }
    }

    async function track(run) {
        renderRun(run);
        while (isActive(run)) {
            await new Promise(resolve => setTimeout(resolve, 3000));
            run = await getStatus(run.repairId);
            renderRun(run);
        }
        if (run?.repairId) {
            const match = attempts().find(([, attempt]) => attempt.repairId === run.repairId);
            if (match) finishRepair(run, ...match);
        }
        if (run?.repairId || run?.status === "completed") await showReport();
    }

    async function submitRepair(key, attempt) {
        let run;
        try {
            const requestKey = key.slice(key.lastIndexOf(":") + 1);
            run = await post("Repair", { checkId, differenceIds: attempt.ids }, requestKey);
        } catch (error) {
            // A lost response can be retried with the same key. An explicit rejection ends this attempt.
            if ([400, 404, 409, 501].includes(error.status)) {
                save(key, null);
                for (const id of attempt.ids) selected.add(id);
            }
            throw error;
        }
        save(key, { ids: attempt.ids, repairId: run.repairId });
        return run;
    }

    async function refresh() {
        const { checks } = await (await get("GetRuns")).json();
        const retained = new Set(checks.map(check => check.checkId));
        for (const key of repairKeys()) {
            const id = key.slice(repairPrefix.length, key.lastIndexOf(":"));
            if (!retained.has(id)) save(key, null);
        }
        const cached = read(reportKey);
        if (cached && !retained.has(cached.checkId)) save(reportKey, null);

        const { check, repair } = currentRun(checks);
        useCheck(check?.checkId);
        checkRun = check;
        repairRuns = check?.repairs ?? [];
        renderHistory();
        for (const [key, attempt] of attempts()) {
            if (attempt.completed) continue;
            if (attempt.repairId) {
                const match = check.repairs.find(item => item.repairId === attempt.repairId);
                if (match && !isActive(match)) finishRepair(match, key, attempt);
            } else {
                // Recover a request whose response was lost before the repair ID was saved.
                await track(await submitRepair(key, attempt));
                return;
            }
        }
        await track(check ? await getStatus(repair?.repairId) : null);
    }

    async function perform(action, initial = false) {
        if (working) return;
        working = true;
        ready = false;
        showError("");
        updateControls();
        try {
            await action();
            ready = true;
        } catch (error) {
            control("progress").hidden = true;
            if (initial && !control("status").hasAttribute("data-state")) {
                showStatus(root, "failed", error.status === 404 ? "Unavailable" : "Status unavailable");
            }
            showError(initial && error.status === 404 && !error.code
                ? "Index Integrity is unavailable on this server."
                : error.message);
            ready = !initial && error.status === 501;
        } finally {
            working = false;
            updateControls();
        }
    }

    startButton.addEventListener("click", () => perform(async () => {
        const run = await post("StartCheck", {});
        useCheck(run.checkId);
        await track(run);
    }));
    repairButton.addEventListener("click", () => perform(async () => {
        const requestKey = Array.from(crypto.getRandomValues(new Uint8Array(16)),
            byte => byte.toString(16).padStart(2, "0")).join("");
        const key = `${repairPrefix}${checkId}:${requestKey}`;
        const attempt = { ids: [...selected] };
        save(key, attempt);
        await track(await submitRepair(key, attempt));
    }));
    refreshButton.addEventListener("click", () => perform(refresh, true));
    filter.addEventListener("change", () => {
        page = 0;
        renderRows();
    });
    prev.addEventListener("click", () => {
        --page;
        renderRows();
    });
    next.addEventListener("click", () => {
        ++page;
        renderRows();
    });
    setInterval(() => {
        const now = Date.now();
        for (const age of root.querySelectorAll(".integrity-age")) {
            const label = ageLabel(age.previousElementSibling.dateTime, now);
            if (age.textContent !== label) age.textContent = label;
        }
    }, 1000);
    perform(refresh, true);
}

const card = document.querySelector("[data-integrity-card]");
if (card) showCard(card);
const workspace = document.querySelector("[data-integrity-page]");
if (workspace) openWorkspace(workspace);
