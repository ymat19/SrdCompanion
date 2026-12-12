/**
 * Fingerprints a function with every name a minifier can rename blanked out, so that a bundler renaming identifiers
 * doesn't change the result.
 *
 * This is a regex-driven scan rather than a parser, kept small for bundle size. It only aims to be stable across
 * builds made with the same minifier: inlined helpers, reordered operands, different quote or number spellings, and
 * shorthand keys written out in full still change the result. Method names and shorthand keys are blanked like any
 * other name, and a label at the start of a block is kept like an object key.
 */
export declare function fingerprintFunction(fn: (...args: never[]) => unknown): string;
/**
 * Splits source into tokens, replacing every name that is not a keyword, a property or an object key with `_`.
 */
export declare function tokenize(src: string): string[];
//# sourceMappingURL=fingerprintFunction.d.ts.map