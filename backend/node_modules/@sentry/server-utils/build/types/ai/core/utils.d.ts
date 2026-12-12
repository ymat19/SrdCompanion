import type { Span, SpanStatus } from '@sentry/core';
/** Recorded in place of file data, which never goes on a span. */
export declare const BLOB_SUBSTITUTE = "[Blob substitute]";
export interface GenAiOptions {
    /**
     * Record input messages/prompts on gen_ai spans. Defaults to the global
     * `dataCollection.genAI.inputs` setting; an explicit value here takes precedence.
     */
    recordInputs?: boolean;
    /**
     * Record output text/responses on gen_ai spans. Defaults to the global
     * `dataCollection.genAI.outputs` setting; an explicit value here takes precedence.
     */
    recordOutputs?: boolean;
}
/**
 * Whether to record the content of a gen_ai call: a boolean for every call, or a function that decides for
 * each call. The function runs once when the call starts, in the caller's async context, so it can read
 * request-scoped state. Returning `undefined` falls back to `dataCollection.genAI`. If it throws, the
 * content is not recorded.
 */
export type GenAiRecordingOption<TCall> = boolean | ((call: TCall) => boolean | undefined);
/** {@link GenAiOptions} of an integration that can decide per call. `TCall` is what the function gets. */
export interface GenAiCallOptions<TCall> {
    /**
     * Record input messages/prompts on gen_ai spans. Defaults to the global
     * `dataCollection.genAI.inputs` setting; an explicit value here takes precedence.
     */
    recordInputs?: GenAiRecordingOption<TCall>;
    /**
     * Record output text/responses on gen_ai spans. Defaults to the global
     * `dataCollection.genAI.outputs` setting; an explicit value here takes precedence.
     */
    recordOutputs?: GenAiRecordingOption<TCall>;
}
/**
 * A method registry entry describes a single instrumented method:
 * which gen_ai operation it maps to and whether it is intrinsically streaming.
 */
export interface InstrumentedMethodEntry {
    /** Operation name (e.g. 'chat', 'embeddings', 'generate_content'). Omit for factory methods that only need result proxying. */
    operation?: string;
    /** True if the method itself is always streaming (not param-based) */
    streaming?: boolean;
    /** When set, the method's return value is re-proxied with this as the base path */
    proxyResultPath?: string;
}
/**
 * Maps method paths to their registry entries.
 * Used by proxy-based AI client instrumentations to determine which methods
 * to instrument, what operation name to use, and whether they stream.
 */
export type InstrumentedMethodRegistry = Record<string, InstrumentedMethodEntry>;
/**
 * Derive the span op from a gen_ai operation name. Inference operations become `gen_ai.<operation>`;
 * non-inference operations (`unknown`) become the generic `function` op.
 */
export declare function getGenAiSpanOp(operationName: string): string;
/**
 * Resolves AI recording options by falling back to the client's `dataCollection.genAI` settings.
 * Precedence: explicit option > dataCollection.genAI > true (genAI data collected by default)
 */
export declare function resolveAIRecordingOptions<T extends GenAiOptions>(options?: T): T & Required<GenAiOptions>;
/**
 * Resolves the recording options of one call, like {@link resolveAIRecordingOptions}, and calls the
 * options that are functions with `call`. Call it once when the call starts, so the functions run in the
 * caller's async context.
 */
export declare function resolveGenAiCallRecording<TCall>(options: GenAiCallOptions<TCall> | undefined, call: TCall): Required<GenAiOptions>;
/** Calls `option` with `call` when it is a function; `undefined` means the option does not decide. */
export declare function resolveRecordingOption<TCall>(option: GenAiRecordingOption<TCall> | undefined, call: TCall): boolean | undefined;
/**
 * Build method path from current traversal
 */
export declare function buildMethodPath(currentPath: string, prop: string): string;
/**
 * A minimal structural check for a web `ReadableStream`.
 *
 * The chunk type is the caller's assumption about the provider's stream (e.g. `Uint8Array` for SSE
 * byte streams); the check itself only looks for the `ReadableStream` methods we rely on.
 */
export declare function isReadableStream<T = unknown>(value: unknown): value is ReadableStream<T>;
/**
 * Build token usage attributes. Input tokens include cache reads and writes, which are subsets.
 */
export declare function getTokenUsageAttributes(promptTokens?: number, completionTokens?: number, cacheCreationInputTokens?: number, cacheReadInputTokens?: number, totalTokens?: number): Record<string, number>;
/** Maps each object value of `record` and keeps the other values as they are. */
export declare function mapObjectValues(record: Record<string, unknown>, fn: (value: Record<string, unknown>, key: string) => unknown): Record<string, unknown>;
/** One assistant turn for {@link setOutputMessagesAttribute}. */
export interface GenAiOutputMessage {
    /** The message's text content, already flattened out of any content-part array. */
    responseText?: string;
    /** Tool calls in either the OpenAI-compatible (`function.name`) or flat (`name`) shape. */
    toolCalls?: unknown[];
    /** Recorded as `finish_reason` on the message, per the `gen_ai.output.messages` schema. */
    finishReason?: string;
}
/**
 * Build the `gen_ai.output.messages` value (assistant messages with text and/or tool-call parts).
 *
 * We set this in addition to the deprecated `gen_ai.response.text` / `gen_ai.response.tool_calls`
 * attributes because Sentry's product reads the model output from `gen_ai.output.messages` first.
 * Relay migrates `gen_ai.response.text` into `gen_ai.output.messages`, but the tool-calls half of
 * that migration is lossy — so tool-call turns would otherwise render an empty Output.
 *
 * Pass an array for providers that can return more than one choice per response; a single object is
 * the common case of one assistant turn.
 */
export declare function setOutputMessagesAttribute(span: Span, messages: GenAiOutputMessage | GenAiOutputMessage[]): void;
export interface StreamResponseState {
    responseId?: string;
    responseModel?: string;
    finishReasons: string[];
    responseTexts: string[];
    toolCalls: unknown[];
    promptTokens?: number;
    completionTokens?: number;
    totalTokens?: number;
    cacheCreationInputTokens?: number;
    cacheReadInputTokens?: number;
    reasoningOutputTokens?: number;
}
/**
 * Reads `signal` from the request options OpenAI and Anthropic take as their second argument.
 */
export declare function getRequestSignal(requestOptions: unknown): AbortSignal | undefined;
/**
 * Checks the signal rather than the error name, because SDK timeouts also throw an `AbortError`. A caller's
 * own `AbortSignal.timeout()` is a timeout too, not a cancellation.
 */
export declare function isCallerAbort(abortSignal: AbortSignal | undefined): boolean;
/**
 * A caller's abort is `cancelled`, anything else `internal_error`.
 */
export declare function getErrorStatus(abortSignal: AbortSignal | undefined): SpanStatus;
/**
 * Overrides the status of a span whose call the caller aborted.
 */
export declare function markCancelledIfAborted(span: Span, abortSignal: AbortSignal | undefined): void;
/**
 * Ends a streaming span by setting all accumulated response attributes and ending the span.
 * Shared across OpenAI, Anthropic, and Google GenAI streaming implementations.
 * `beforeSpanEnd` runs after the attributes are set, right before the span ends.
 */
export declare function endStreamSpan(span: Span, state: StreamResponseState, recordOutputs: boolean, beforeSpanEnd?: () => void): void;
/**
 * Extract system instructions from messages array.
 * Finds the first system message and formats it according to OpenTelemetry semantic conventions.
 *
 * @param messages - Array of messages to extract system instructions from
 * @returns systemInstructions (JSON string) and filteredMessages (without system message)
 */
export declare function extractSystemInstructions(messages: unknown[] | unknown): {
    systemInstructions: string | undefined;
    filteredMessages: unknown[] | unknown;
};
/**
 * Wraps a promise-like object to preserve additional methods (like .withResponse())
 * that AI SDK clients (OpenAI, Anthropic) attach to their APIPromise return values.
 *
 * Standard Promise methods (.then, .catch, .finally) are routed to the instrumented
 * promise to preserve Sentry's span instrumentation, while custom SDK methods are
 * forwarded to the original promise to maintain the SDK's API surface.
 */
export declare function wrapPromiseWithMethods<R>(originalPromiseLike: Promise<R>, instrumentedPromise: Promise<R>): Promise<R>;
//# sourceMappingURL=utils.d.ts.map