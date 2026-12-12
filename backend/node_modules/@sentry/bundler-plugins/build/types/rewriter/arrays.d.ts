import type { BaseNode } from './ast';
import type { RewriteState } from './rewriter';
/**
 * Replace an array literal of identifiers with `build(names)`, where `names`
 * holds each identifier once, in source order. An empty array is left alone.
 * An array holding anything other than plain identifiers is left alone and
 * recorded as skipped under `label`.
 *
 * @returns whether the array was replaced
 */
export declare function wrapArrayLiteral(state: RewriteState, arrayNode: BaseNode, label: string, build: (names: string[]) => string): boolean;
//# sourceMappingURL=arrays.d.ts.map