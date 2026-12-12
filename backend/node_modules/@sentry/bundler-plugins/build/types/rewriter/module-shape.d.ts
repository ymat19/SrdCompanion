import type { ProgramBody } from './ast';
/** Binding name used for a module's default export. */
export declare const DEFAULT_EXPORT = "default";
/** A resolved superclass reference: a bare identifier or a `ns.Member` expression. */
export type SuperRef = {
    kind: 'identifier';
    name: string;
} | {
    kind: 'member';
    object: string;
    property: string;
};
/** The declarations of a single module that binding resolution needs. */
export interface ModuleShape {
    /** Top-level class names → their superclass reference (absent when the class has no `extends`). */
    classes: Map<string, SuperRef | undefined>;
    /** Local binding name → the import it came from (`imported` is `default` for a default import). */
    imports: Map<string, {
        source: string;
        imported: string;
    }>;
    /** Local binding name → module specifier, for `import * as ns from '...'`. */
    namespaces: Map<string, string>;
    /** Exported name → the re-export it came from, for `export { x as y } from '...'`. */
    reexports: Map<string, {
        source: string;
        imported: string;
    }>;
    /** Exported name → local binding name, for `export { x as y }` without a source. */
    localExports: Map<string, string>;
    /** Module specifiers of bare `export * from '...'` declarations. */
    starExports: string[];
    /** `export default <Identifier>` — the local name it refers to. */
    defaultExportName?: string;
    /** True when the module's default export is a class declaration/expression. */
    defaultExportIsClass?: boolean;
    /** Superclass of an anonymous `export default class extends X`. */
    defaultExportSuper?: SuperRef;
}
/** Collect the shape of a module from its parsed AST. */
export declare function shapeFromAst(ast: ProgramBody): ModuleShape;
/**
 * Extract the module shape from unprocessed source, such as a sibling module
 * read off disk. Returns `undefined` when the source does not parse.
 */
export declare function shapeFromSource(code: string, id: string): ModuleShape | undefined;
//# sourceMappingURL=module-shape.d.ts.map