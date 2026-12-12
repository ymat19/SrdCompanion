import type { ProgramBody } from './ast';
/** A base class, named by the module it is imported from and its export name. */
export interface BaseClassRef {
    module: string;
    name: string;
}
/**
 * Find top-level classes that (transitively, within this module) extend the
 * given base class. A superclass must be a plain identifier (`extends Base`)
 * or member access (`extends ns.Base`).
 *
 * Only same-file base chains are resolvable here; a base class imported from
 * another module under a different name is invisible.
 */
export declare function findClassesExtending(ast: ProgramBody, base: BaseClassRef): Set<string>;
//# sourceMappingURL=class-extends.d.ts.map