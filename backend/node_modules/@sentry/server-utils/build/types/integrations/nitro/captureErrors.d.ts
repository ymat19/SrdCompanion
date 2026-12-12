import type { Integration } from '@sentry/core';
import type { NitroCapturedErrorContext, NitroShouldHandleError, NitroShouldHandleTaskError, NitroTaskEvent } from './nitroTypes';
/** The `nitroIntegration` instance, as the error capture reads it from the client. */
export interface NitroIntegration extends Integration {
    getShouldHandleError?: () => NitroShouldHandleError | undefined;
    getShouldHandleTaskError?: () => NitroShouldHandleTaskError | undefined;
}
/**
 * Captures an error passed to Nitro's `error` hook and sends it to Sentry, unless the `shouldHandleError` option of
 * `nitroIntegration` skips it.
 */
export declare function captureNitroRequestError(error: unknown, errorContext?: NitroCapturedErrorContext): Promise<void>;
/**
 * Captures an error thrown by a Nitro task and sends it to Sentry, unless the `shouldHandleTaskError` option of
 * `nitroIntegration` skips it.
 */
export declare function captureNitroTaskError(error: unknown, task: NitroTaskEvent): Promise<void>;
//# sourceMappingURL=captureErrors.d.ts.map