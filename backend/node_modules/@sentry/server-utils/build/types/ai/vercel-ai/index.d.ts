/**
 * Derive the `gen_ai.usage.*` cache/reasoning/prediction token attributes from an AI SDK
 * `providerMetadata` object.
 *
 * Used by the `ai` >= 7 tracing-channel subscriber, which receives `providerMetadata` as an object on
 * the channel result. Pass the already-parsed object; unknown/empty input yields `{}`.
 */
export declare function getProviderMetadataAttributes(providerMetadata: unknown): Record<string, number | string>;
//# sourceMappingURL=index.d.ts.map