import type { ProgramBody } from './ast';
import type { RewriteState } from './rewriter';
/** Whether the module already binds `name` to the export of the same name from `module`. */
export declare function hasImport(ast: ProgramBody, module: string, name: string): boolean;
/** Adds an import statement after the hashbang and directives, once per module. */
export declare function addImport(state: RewriteState, ast: ProgramBody, statement: string): void;
//# sourceMappingURL=imports.d.ts.map