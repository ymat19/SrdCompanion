import type { Span } from '@sentry/core';
import type { ChatCompletionChunk, ResponseFunctionCall, ResponseStreamingEvent } from './types';
/**
 * Check if streaming event is from the Responses API
 */
export declare function isResponsesApiStreamEvent(event: unknown): event is ResponseStreamingEvent;
/**
 * Check if streaming event is a chat completion chunk
 */
export declare function isChatCompletionChunk(event: unknown): event is ChatCompletionChunk;
/**
 * Check if a Responses API output item is a function call
 */
export declare function isResponseFunctionCall(item: unknown): item is ResponseFunctionCall;
/**
 * Add response attributes to a span using duck-typing.
 * Works for Chat Completions, Responses API, Embeddings, and Conversations API responses. Decision
 * answers are only recorded when `operationName` is `decide`.
 */
export declare function addResponseAttributes(span: Span, result: unknown, recordOutputs?: boolean, operationName?: string): void;
/**
 * Extract request parameters including model settings and conversation context
 */
export declare function extractRequestParameters(params: Record<string, unknown>): Record<string, unknown>;
//# sourceMappingURL=utils.d.ts.map