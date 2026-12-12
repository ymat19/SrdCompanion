/**
 * Reads the cron jobs of `vercel.json` when the build runs on Vercel. The SDKs inject the result into the server
 * bundle as `globalThis._sentryVercelCronsConfig`, where `vercelCronsIntegration` reads it.
 *
 * @returns the JSON of the `crons` array, or `undefined` when there are no cron jobs to monitor.
 */
export declare function readVercelCronsJson(rootDir: string): string | undefined;
//# sourceMappingURL=vercel-crons.d.ts.map