import type { ProgramBody } from './ast';
export type ModuleLang = 'js' | 'jsx' | 'ts' | 'tsx';
/** Parses a module into an ESTree program. Throws when the code does not parse. */
export type ModuleParser = (code: string, id: string) => ProgramBody;
/** The part of a bundler's plugin context that can parse code. */
export interface ParserContext {
    meta?: {
        rolldownVersion?: string;
    };
    parse?(input: string, options?: object | null): unknown;
}
/** Resolves once `oxc-parser` has loaded or failed to load, with whether it is available. */
export declare function loadParser(): Promise<boolean>;
export declare function isParserLoading(): boolean;
/** The source dialect a module id names by its extension. */
export declare function langFromId(id: string): ModuleLang;
/**
 * The default {@link ModuleParser}, over `oxc-parser`. Throws when `oxc-parser`
 * has not loaded; see {@link loadParser}.
 */
export declare function parseModule(code: string, id: string, lang?: ModuleLang): ProgramBody;
/**
 * A parser over Rolldown's own `this.parse`, which reads TypeScript when told
 * the dialect. Rollup's `this.parse` cannot, so it is not used.
 */
export declare function bundlerParser(context: ParserContext | undefined): ModuleParser | undefined;
//# sourceMappingURL=parse.d.ts.map