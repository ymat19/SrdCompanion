// src/rewriter/report.ts
function createReport() {
	return {
		wrapped: [],
		skipped: [],
		alreadyWrapped: []
	};
}
/** The warning for the skipped sites of a module, or `undefined` when none were skipped. */
function formatReport(report, id) {
	if (report.skipped.length === 0) return void 0;
	return `[Sentry] Could not auto-instrument ${report.skipped.join(" and ")} in ${id}.`;
}
exports.createReport = createReport;
exports.formatReport = formatReport;

//# sourceMappingURL=report.js.map