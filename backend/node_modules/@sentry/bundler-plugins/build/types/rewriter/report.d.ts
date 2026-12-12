/** What a rewrite did with the sites it found, by site label. */
export interface RewriteReport {
    wrapped: string[];
    /** Sites the rewrite could not wrap, for the user to wrap by hand. */
    skipped: string[];
    /** Sites the user already wrapped. */
    alreadyWrapped: string[];
}
export declare function createReport(): RewriteReport;
/** The warning for the skipped sites of a module, or `undefined` when none were skipped. */
export declare function formatReport(report: RewriteReport, id: string): string | undefined;
//# sourceMappingURL=report.d.ts.map