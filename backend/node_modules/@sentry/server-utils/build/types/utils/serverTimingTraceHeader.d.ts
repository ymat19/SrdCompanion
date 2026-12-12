import type { Client } from '@sentry/core';
/**
 * Sends the trace of the request in a `Server-Timing` header of the document responses that
 * `wrapServerRequestHandler` returns, so the browser SDK continues it in the pageload span. The
 * counterpart of `addServerTimingTraceHeader` of `@sentry/node` for runtimes with web `Request`
 * handlers. Framework SDKs turn it on; it is off by default.
 */
export declare function addServerTimingTraceHeader(client: Client): void;
/**
 * Adds the trace of the current context to the `Server-Timing` header of a document response that
 * no shared cache may store, as `@sentry/node` does. A cache would replay the trace, and the sampling
 * decision, of one visitor to everyone who gets the cached copy. An existing `sentry-trace` entry of
 * the app is left alone.
 *
 * A `fetch` response has immutable headers, so it is copied then.
 */
export declare function withServerTimingTraceHeader<R extends Response | undefined>(client: Client, response: R): R;
//# sourceMappingURL=serverTimingTraceHeader.d.ts.map