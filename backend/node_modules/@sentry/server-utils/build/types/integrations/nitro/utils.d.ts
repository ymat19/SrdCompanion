export declare const INTEGRATION_NAME: 'Nitro';
interface H3HTTPError extends Error {
    status: number;
    cause?: unknown;
    unhandled?: boolean;
}
export declare function isH3HTTPError(error: unknown): error is H3HTTPError;
/**
 * Skips `HTTPError`s with a 3xx or 4xx status that the app throws.
 *
 * h3 wraps a thrown error that is not an `HTTPError`, copies its status and sets `unhandled: true`.
 * So a 401 from an upstream API is still sent.
 */
export declare function defaultShouldHandleError(error: unknown): boolean;
export {};
//# sourceMappingURL=utils.d.ts.map