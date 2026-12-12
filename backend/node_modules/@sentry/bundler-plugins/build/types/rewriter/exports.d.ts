import type { BaseNode, ClassDeclarationNode, ExportDefaultNode, ExportNamedNode, ExportSpecifierNode, ProgramBody } from './ast';
import type { RewriteState } from './rewriter';
/** Builds the expression that wraps `target`, e.g. `target => \`wrap(${target})\``. */
export type WrapExpression = (target: string) => string;
/**
 * Handles one export specifier of a statement passed to {@link wrapSpecifierExports}.
 * Returns the `Wrapped as Exported` pair to emit in its place, or `undefined`
 * to keep the specifier as written. Statements the pair depends on go onto
 * `prelude`, which is emitted before the rebuilt export.
 */
export type SpecifierWrapper = (specifier: ExportSpecifierNode, sourceLiteral: string | undefined, prelude: string[]) => string | undefined;
/** Top-level class declarations, exported or not, by name. */
export declare function collectTopLevelClasses(ast: ProgramBody): Map<string, ClassDeclarationNode>;
/** Top-level value binding name → the statement that declares it. */
export declare function collectDeclaringStatements(ast: ProgramBody): Map<string, BaseNode>;
/**
 * Top-level bindings already assigned the result of one of `wrapperNames`
 * (`const X = wrap(...)`), so exporting one must not wrap it a second time.
 */
export declare function collectManuallyWrappedLocals(ast: ProgramBody, wrapperNames: readonly string[]): Set<string>;
/** The value export statements (`export const`, `export { }`) that export `name`. */
export declare function findNamedExports(ast: ProgramBody, name: string): ExportNamedNode[];
/**
 * Wrap a binding declared in this module and return the binding that holds the wrapper.
 *
 * The declaration is left exactly as written, so a class or function keeps its
 * `Function.prototype.name`. Only the *export* has to become the wrapper, so the wrapper gets its
 * own binding and the export is aliased to it.
 */
export declare function wrapLocalBinding(state: RewriteState, localName: string, declaringNode: BaseNode, wrap: WrapExpression): string;
/**
 * Wrap `localName` where an inline export declares it (`export class X {}`,
 * `export const x = ...`, `export function x() {}`). The `export` keyword is
 * replaced by an export clause that aliases the name to the wrapper. Other
 * names the same declaration exports are exported again, through their
 * wrapper when a later call wraps them too.
 *
 * @returns whether the declaration exports `localName`
 */
export declare function wrapInlineExport(state: RewriteState, exportNode: ExportNamedNode, localName: string, wrap: WrapExpression): boolean;
/**
 * Wrap the specifiers of an `export { ... }` statement that `wrapSpecifier` picks.
 *
 * Each such specifier is re-pointed at a binding holding the wrapper, which means rebuilding the
 * statement; the other specifiers are carried over verbatim. A binding that lives in **another**
 * module is first bound under a private name (see {@link wrapForeignExport}), since an import
 * binding cannot be reassigned and the `from` form has no local binding at all.
 */
export declare function wrapSpecifierExports(state: RewriteState, node: ExportNamedNode, wrapSpecifier: SpecifierWrapper): void;
/**
 * Wrap a binding that comes from another module: imported and re-exported
 * (`sourceLiteral` undefined), or re-exported directly (`export { x } from`).
 * Pushes the statements that bind the wrapper onto `prelude` and returns the
 * pair to export.
 */
export declare function wrapForeignExport(state: RewriteState, localName: string, exportedAs: string, sourceLiteral: string | undefined, prelude: string[], wrap: WrapExpression): string;
/**
 * Wrap `export default <declaration or expression>`.
 *
 * `export default Foo`, where `Foo` already has a wrapper binding (a class
 * also exported by name), is re-pointed at that binding instead of wrapping
 * twice.
 */
export declare function wrapDefaultExport(state: RewriteState, node: ExportDefaultNode, wrap: WrapExpression): void;
/**
 * `export { handler as default }`, the form bundlers emit for a default export. The export is set
 * in two steps. Right after `handler` is declared, it is bound to `handler` as-is, so a circular
 * import that reads it during module evaluation gets the handler, as before the transform. At the
 * end of the module, it is rebound to the wrapper, so a handler assigned or given methods later is
 * wrapped as it ends up. The binding is a `var`: a read before `handler` is declared gets
 * `undefined`, as it would from the bundler's own `var`, where a `const` would throw and stop the
 * Worker from starting.
 *
 * @returns the pair to export in place of the specifier
 */
export declare function wrapDefaultSpecifier(state: RewriteState, localName: string, declaringStatement: BaseNode | undefined, wrap: WrapExpression): string;
/**
 * `export { default } from './handler'` and `export { x as default } from './handler'`.
 *
 * The original re-export is a live binding to the handler module's export, but the wrapper is not
 * set until this module's body runs. A circular import that reads the default export before then
 * gets `undefined` instead of the handler. The binding is a `var` so that the read does not throw,
 * as a `const` would, and stop the Worker from starting. See `wrapDefaultSpecifier`.
 *
 * @returns the pair to export in place of the specifier
 */
export declare function wrapDefaultReexport(state: RewriteState, localName: string, sourceLiteral: string, prelude: string[], wrap: WrapExpression): string;
//# sourceMappingURL=exports.d.ts.map