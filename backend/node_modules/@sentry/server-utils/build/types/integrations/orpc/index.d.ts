import type { ORPCShouldHandleError } from './instrumentation';
export interface ORPCIntegrationOptions {
    /**
     * Decides whether an error thrown by a procedure is captured as an issue.
     *
     * By default, `ORPCError`s that oRPC responds to with a 4xx status (e.g. the `NOT_FOUND` code) are not captured.
     * With a custom `errorStatusMap` on the oRPC handler, pass a matching `shouldHandleError`.
     */
    shouldHandleError?: ORPCShouldHandleError;
}
/**
 * Adds Sentry tracing and error capture for [oRPC](https://orpc.dev) v2 procedures.
 *
 * Requires the Sentry runtime hook or bundler plugin, which instrument `@orpc/server`.
 */
export declare const orpcIntegration: (options?: ORPCIntegrationOptions | undefined) => import("@sentry/core").Integration & {
    name: "ORPC";
};
//# sourceMappingURL=index.d.ts.map