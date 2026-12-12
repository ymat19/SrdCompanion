import type { Span, SpanAttributeValue } from '@sentry/core';
import type { GenAiSpanResult } from '../core/span-hooks';
import type { GenAiMessagePart } from '../types';
/** A call with `agent` runs one of Google's hosted agents (e.g. Deep Research) rather than a single model call. */
export declare function getInteractionOperation(params: Record<string, unknown> | undefined): 'chat' | 'invoke_agent';
export declare function getInteractionSpanName(attributes: Record<string, SpanAttributeValue>): string;
export declare function extractInteractionRequestAttributes(params: Record<string, unknown> | undefined, recordInputs: boolean): Record<string, SpanAttributeValue>;
export declare function addInteractionInputAttributes(span: Span, params: Record<string, unknown>): void;
/**
 * Inline media is reported by modality and media type only: its `data` is base64, which the conventions
 * require to be dropped.
 */
export declare function interactionContentToPart(content: Record<string, unknown>): GenAiMessagePart | undefined;
/** Shared with `decisions.create`, which reports usage the same way. */
export declare function getInteractionUsageAttributes(usage: unknown): Record<string, number>;
export declare function addInteractionResponseAttributes(span: Span, response: unknown, recordOutputs: boolean): void;
/** Collects the streamed events. Usage, id and model arrive on the final `interaction.complete(d)` event. */
export declare function instrumentInteractionStream(stream: AsyncIterable<unknown>, span: Span, recordOutputs: boolean, abortSignal?: AbortSignal, beforeSpanEnd?: (result: GenAiSpanResult<never>) => void): AsyncGenerator<unknown, void, unknown>;
//# sourceMappingURL=interactions.d.ts.map