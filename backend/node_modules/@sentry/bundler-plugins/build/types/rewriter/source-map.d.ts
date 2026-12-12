import type MagicString from 'magic-string';
import { SourceMap } from 'magic-string';
/**
 * The map of a rewritten module. `namesFrom` is the module's AST. With it,
 * the map gets the names of the identifiers it has segments for.
 */
export declare function generateMap(ms: MagicString, code: string, id: string, namesFrom?: unknown): SourceMap;
//# sourceMappingURL=source-map.d.ts.map