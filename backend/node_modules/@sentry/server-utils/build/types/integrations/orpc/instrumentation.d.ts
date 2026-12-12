/** Decides whether an error thrown by an oRPC procedure is captured as an issue. */
export type ORPCShouldHandleError = (error: unknown) => boolean;
/**
 * Captures every error except `ORPCError`s that oRPC responds to with a 4xx status, such as `NOT_FOUND` or
 * input validation failures, and abort errors. oRPC responds to any error other than an `ORPCError` with a 500.
 */
export declare function defaultShouldHandleError(error: unknown): boolean;
/**
 * Traces oRPC procedure calls and captures the errors that `RPCHandler` turns into error responses.
 *
 * `executeProcedureInternal` runs the middleware chain and the handler of one procedure call. It also runs for
 * server-side clients (`createRouterClient`, `call`), whose errors go back to the caller, so it only records the
 * span and remembers the error. The capture happens in `RPCHandlerCodec#encodeError`, where oRPC encodes an error
 * into a response that no HTTP error handler sees.
 */
export declare function instrumentORPC(shouldHandleError: ORPCShouldHandleError): void;
//# sourceMappingURL=instrumentation.d.ts.map