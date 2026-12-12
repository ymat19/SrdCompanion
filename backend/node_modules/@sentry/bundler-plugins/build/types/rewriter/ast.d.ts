export interface BaseNode {
    type: string;
    start: number;
    end: number;
}
export interface ProgramBody {
    body: BaseNode[];
    hashbang?: BaseNode | null;
}
export interface IdentifierNode extends BaseNode {
    name: string;
}
/** An `Identifier` or, for `export { x as "name" }`, a string `Literal`. */
export interface NameNode {
    type: string;
    name?: string;
    value?: unknown;
}
export interface CallExpressionNode extends BaseNode {
    callee?: {
        type: string;
        name?: string;
        property?: {
            type: string;
            name?: string;
        };
    };
    arguments?: BaseNode[];
}
export interface MemberExpressionNode extends BaseNode {
    object?: {
        type: string;
        name?: string;
    };
    property?: {
        type: string;
        name?: string;
    };
}
export interface ClassDeclarationNode extends BaseNode {
    id?: IdentifierNode | null;
    superClass?: BaseNode | null;
    decorators?: BaseNode[] | null;
}
export interface ExportDefaultNode extends BaseNode {
    declaration: BaseNode;
}
export interface ExportSpecifierNode extends BaseNode {
    local?: NameNode;
    exported?: NameNode;
    exportKind?: string;
}
export interface ExportNamedNode extends BaseNode {
    declaration?: BaseNode | null;
    source?: (BaseNode & {
        value?: unknown;
    }) | null;
    specifiers?: ExportSpecifierNode[];
    exportKind?: string;
}
export interface ExportAllNode extends BaseNode {
    source?: {
        value?: unknown;
    };
    exported?: NameNode | null;
    exportKind?: string;
}
export interface VariableDeclaratorNode {
    id?: BaseNode | null;
    init?: BaseNode | null;
}
export interface VariableDeclarationNode extends BaseNode {
    declarations?: VariableDeclaratorNode[];
}
export interface ImportSpecifierNode {
    type: string;
    imported?: NameNode;
    local?: NameNode;
    importKind?: string;
}
export interface ImportDeclarationNode extends BaseNode {
    source?: {
        value?: unknown;
    };
    specifiers?: ImportSpecifierNode[];
    importKind?: string;
}
export interface ArrayExpressionNode extends BaseNode {
    elements?: Array<BaseNode | null>;
}
export interface PropertyNode extends BaseNode {
    key?: NameNode;
    value?: BaseNode;
    computed?: boolean;
}
/** The declaration a top-level statement makes, looking through `export` (`export const x = ...`). */
export declare function declarationOf(node: BaseNode): BaseNode | null | undefined;
/**
 * The expression a class extends, looking through parentheses and through
 * an assignment that caches it. Decorator transforms emit that assignment,
 * as in `class A extends (_Base = Base)`.
 */
export declare function superClassTarget(superClass: BaseNode | null | undefined): BaseNode | null | undefined;
/** Whether `node` calls `methodName`, either bare (`fn()`) or as a member (`ns.fn()`). */
export declare function isCallToMethod(node: BaseNode, methodName: string): boolean;
export declare function isAnonymousFunctionOrClass(node: BaseNode): boolean;
/** `export type { X }` or `export { type X }`, which TypeScript erases. */
export declare function isTypeOnlyExport(node: {
    exportKind?: string;
}): boolean;
/** The name an export or import specifier refers to, for both `x` and `"x"`. */
export declare function exportedName(node: NameNode | undefined): string | undefined;
/**
 * The offset after the hashbang and the directive prologue (`'use server'`),
 * where code may be inserted without changing what the module means.
 */
export declare function directivesEnd(ast: ProgramBody): number;
/**
 * The binding names a declaration introduces, including names inside
 * destructuring patterns. `undefined` for a declaration that binds no runtime
 * value (`interface`, `type`).
 */
export declare function declaredNames(declaration: BaseNode): string[] | undefined;
/** Visit `node` and every node below it, parents first. */
export declare function walk(node: unknown, visit: (node: BaseNode) => void): void;
//# sourceMappingURL=ast.d.ts.map