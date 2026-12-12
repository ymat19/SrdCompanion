/** Maps the AI SDK `experimental_extract` input and output to the Clairic shape of the `gen_ai.extract` schemas. */
import type { ExtractRequest } from '@sentry/conventions/attributes';
interface ExtractState {
    request: Pick<ExtractRequest, 'state' | 'images' | 'documents'>;
    /** For each AI SDK state part, the offset of its text in `request.state`, or `'image'` for an image part. */
    parts: (number | 'image' | undefined)[];
}
/**
 * Clairic takes the text as one `state` string, with images and PDF documents in their own arrays. The AI SDK
 * also takes a JSON object, or an array of text, JSON and file parts. Join the text of the parts and keep the
 * offset of each part, so that the answer spans point into the joined `state`.
 */
export declare function toExtractState(state: unknown): ExtractState;
/**
 * The AI SDK also takes JSON or `null` as field `instructions`, but the schema allows only a string.
 */
export declare function toExtractFields(fields: unknown): unknown;
/**
 * The AI SDK normalizes the provider's extraction answers. Map them back to the provider shape of
 * `gen_ai.output.messages` on `gen_ai.extract` spans. The AI SDK does not expose `truncated`.
 */
export declare function toExtractAnswers(answers: Record<string, unknown>, parts: ExtractState['parts']): Record<string, unknown>;
export {};
//# sourceMappingURL=extract.d.ts.map