export declare const MAX_RUNTIME_MINUTES: number;
/**
 * Sends Crons check-ins for the cron jobs of `vercel.json`, which Vercel runs as GET requests with a `vercel-cron`
 * user agent. The monitor slug is the path of the cron job, and its schedule is the monitor config.
 * The root span of the request gets the `faas.cron` and `faas.trigger` attributes.
 *
 * A check-in starts and finishes with the root span of the request, so tracing must be enabled (any sample rate).
 * The SDK build plugin injects the cron jobs. Without them, this integration does nothing.
 */
export declare const vercelCronsIntegration: () => import("@sentry/core").Integration & {
    name: "VercelCrons";
};
//# sourceMappingURL=vercel-crons.d.ts.map