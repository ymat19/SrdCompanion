import type { SourceMap } from 'magic-string';
import type { ProgramBody } from './ast';
import { type EditList, type EditTarget } from './edits';
import { type ModuleParser, type ParserContext } from './parse';
import { type RewriteReport } from './report';
/** The edits a rewrite makes to one module, shared by every rule that runs on it. */
export interface RewriteState extends EditList {
    /** The module as it was read. Edit positions refer to it. */
    original: string;
    /** Set once the rewritten code references a binding the caller must import. */
    needsImport: boolean;
    /** Local binding name → the binding that holds its wrapper. */
    wrappedLocals: Map<string, string>;
    /** Import statements already added to this module. */
    imports: Set<string>;
    report: RewriteReport;
}
export declare function createRewriteState(code: string): RewriteState;
/** Which modules a rule runs on. Every given condition must hold. */
export interface RuleInclude {
    /** Tested against the full module id. */
    id?: RegExp;
    /** Tested against the last path segment of the module id. */
    basename?: RegExp;
    /** Module ids the rule does not run on. */
    exclude?: RegExp;
    /**
     * The name of the Vite environment, or a test on it. The name is
     * `undefined` when the bundler has no environments.
     */
    environment?: string | ((name: string | undefined) => boolean);
    /** Substrings the source must contain, checked before parsing. */
    contains?: string[];
    /** Tested against the source before parsing. */
    code?: RegExp;
}
/** The part of a bundler's plugin context that rules can use. */
export interface PluginContextLike extends ParserContext {
    environment?: {
        name?: string;
    };
    resolve?(source: string, importer?: string): Promise<{
        id: string;
    } | null | undefined>;
    warn?(message: string): void;
}
export interface RuleContext {
    /**
     * Parsed on the first read, so a rule that only reads `code` costs no
     * parse. The read throws when the module does not parse. The rewriter
     * then skips the rule without a warning.
     */
    ast: ProgramBody;
    code: string;
    id: string;
    state: RewriteState;
    /** `undefined` when the rewriter got no plugin context. */
    plugin?: PluginContextLike;
}
export interface RewriteRule {
    name: string;
    include: RuleInclude;
    /**
     * Records the rule's edits on `ctx.state`. When it throws, or when its
     * edits overlap those of an earlier rule, the rewriter drops all changes
     * the rule made to the state and logs a warning.
     */
    apply(ctx: RuleContext): void | Promise<void>;
}
export interface RewriterOptions {
    /**
     * Defaults to Rolldown's `this.parse` when the transform gets a Rolldown
     * plugin context, and to {@link parseModule} otherwise.
     */
    parse?: ModuleParser;
    /**
     * Receives the warning for sites a rule could not wrap, and the warning
     * for a dropped rule. Without a logger, the second goes to the console.
     */
    logger?: {
        warn(message: string): void;
    };
    /**
     * Adds identifier names to the map of a module that was parsed. SWC takes
     * names only from the map it gets, so a loader for Next.js needs them.
     */
    mapNames?: boolean;
}
export interface RewriteOutput {
    code: string;
    /** Not set when the edits went to the bundler's own MagicString. */
    map?: SourceMap;
}
/** The third argument of Rolldown's `transform` hook. */
export interface TransformMeta {
    /** Rolldown's native MagicString, which it passes on request. */
    magicString?: EditTarget;
}
export interface CallSiteRewriter {
    /**
     * Runs every matching rule on one module. Returns `null` when nothing
     * changed. The result is a promise only while `oxc-parser` is still
     * loading, or when a rule's `apply` returns one.
     *
     * @param context the bundler's plugin context
     */
    transform(code: string, id: string, context?: PluginContextLike, meta?: TransformMeta): RewriteOutput | null | Promise<RewriteOutput | null>;
}
export declare function createCallSiteRewriter(rules: RewriteRule[], options?: RewriterOptions): CallSiteRewriter;
//# sourceMappingURL=rewriter.d.ts.map