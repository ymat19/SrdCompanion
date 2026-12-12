import type { HandlerDataUnhandledRejection } from '../types/instrument';
/**
 * Add an instrumentation handler for when an unhandled promise rejection is captured.
 *
 * Use at your own risk, this might break without changelog notice, only used internally.
 * @hidden
 * @deprecated The browser SDK listens for unhandled rejections itself. This will be removed in the next major version.
 */
export declare function addGlobalUnhandledRejectionInstrumentationHandler(handler: (data: HandlerDataUnhandledRejection) => void): void;
//# sourceMappingURL=globalUnhandledRejection.d.ts.map