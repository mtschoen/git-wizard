// Prints the analyzer execution records, missing tools, engine failures and finding counts of an aislop JSON report.
// With `--exit-reason <failBelow>` it instead prints one line naming why a nonzero exit left the score at or above failBelow.
const writeLine = (line) => process.stdout.write(`${line}\n`);

function tierMismatch(report, tier) {
    const reduced = tier === "pull-request";
    const skipped = report.skippedByRequest ?? [];
    if (!Array.isArray(skipped) || (reduced ? skipped.length !== 1 || skipped[0] !== "lint.csharp.jb" : skipped.length !== 0)) {
        const expected = reduced ? "only lint.csharp.jb" : "no engines";
        return `expected skippedByRequest to list ${expected}; got ${JSON.stringify(skipped)}`;
    }
    const executions = report.engines?.lint?.executions ?? [];
    for (const [tool, status] of [
        ["jb inspectcode", reduced ? "skipped-by-request" : "ran"],
        ["roslynator", "ran"],
    ]) {
        const statuses = executions.filter((execution) => execution.tool === tool).map((execution) => execution.status);
        if (statuses.length !== 1 || statuses[0] !== status) {
            return `expected one ${tool} execution with status ${status}; got ${JSON.stringify(statuses)}`;
        }
    }
    return null;
}

function printExitReason(report, failBelow, engines, missingTools, engineFailures) {
    const reasons = [];
    if (missingTools.length > 0) reasons.push(`missing tools: ${missingTools.join(", ")}`);
    if (engineFailures.length > 0) reasons.push(`engine failures: ${engineFailures.join("; ")}`);
    const failedEngines = Object.entries(engines).filter(([, engine]) => engine.failed).map(([name]) => name);
    if (failedEngines.length > 0) reasons.push(`failed engines: ${failedEngines.join(", ")}`);
    if (report.score >= failBelow) {
        writeLine(
            `aislop gate: exited nonzero at score ${report.score} (failBelow ${failBelow}); ` +
                `${reasons.join("; ") || "no missing tool or engine failure in the report, inspect it"}`,
        );
    }
}

function printSummary(report, engines, missingTools, engineFailures) {
    for (const [name, engine] of Object.entries(engines)) {
        const seconds = ((engine.elapsed ?? 0) / 1000).toFixed(1);
        const state = engine.skipped ? "skipped" : "ran";
        writeLine(`aislop engine ${name}: ${state}, ${engine.issues ?? 0} issues, ${seconds}s`);
        for (const execution of engine.executions ?? []) {
            const analyzed = execution.analyzedProjects ?? [];
            const targets = (execution.targets ?? []).join(", ") || "none";
            const reason = execution.reason ? `, reason: ${execution.reason}` : "";
            writeLine(
                `aislop analyzer ${execution.tool}: ${execution.status}${reason}, ` +
                    `${((execution.elapsed ?? 0) / 1000).toFixed(1)}s, targets: ${targets}, ` +
                    `${analyzed.length} analyzed projects, ${(execution.excludedProjects ?? []).length} excluded`,
            );
            for (const project of analyzed) writeLine(`aislop analyzer ${execution.tool} analyzed: ${project}`);
        }
    }
    writeLine(`aislop missing tools: ${missingTools.join(", ") || "none"}`);
    for (const failure of engineFailures) writeLine(`aislop engine failure: ${failure}`);
    const counts = new Map();
    for (const diagnostic of report.diagnostics ?? []) {
        const key = `${diagnostic.engine ?? "unknown"}/${diagnostic.severity ?? "unknown"}`;
        counts.set(key, (counts.get(key) ?? 0) + 1);
    }
    const text = [...counts].map(([key, count]) => `${key}=${count}`).join(" ");
    writeLine(`aislop findings by engine/severity: ${text || "none"}`);
}

function main(args) {
    const tierIndex = args.indexOf("--verify-tier");
    const tier = args[tierIndex + 1];
    if (tierIndex !== -1 && tier !== "full" && tier !== "pull-request") {
        console.error("--verify-tier requires full or pull-request");
        return 2;
    }
    const report = JSON.parse(require("node:fs").readFileSync(process.env.REPORT, "utf8"));
    if (tierIndex !== -1) {
        const mismatch = tierMismatch(report, tier);
        if (mismatch) console.error(`aislop ${tier} tier: ${mismatch}`);
        return mismatch ? 1 : 0;
    }
    const engines = report.engines ?? {};
    const missingTools = [
        ...new Set([...(report.missingTools ?? []), ...Object.values(engines).flatMap((engine) => engine.missingTools ?? [])]),
    ];
    const engineFailures = Object.entries(engines).flatMap(([name, engine]) =>
        (engine.failures ?? []).map(
            (failure) => `${name} ${failure.tool ?? "unknown"} ${failure.target ?? "unknown"}: ${failure.reason ?? "no reason"}`,
        ),
    );
    const exitReasonIndex = args.indexOf("--exit-reason");
    if (exitReasonIndex !== -1) {
        printExitReason(report, Number(args[exitReasonIndex + 1]), engines, missingTools, engineFailures);
    } else {
        printSummary(report, engines, missingTools, engineFailures);
    }
    return 0;
}

module.exports = { tierMismatch };
if (require.main === module) process.exitCode = main(process.argv.slice(2));
