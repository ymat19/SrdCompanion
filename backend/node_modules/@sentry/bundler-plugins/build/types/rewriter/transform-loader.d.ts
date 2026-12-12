import { type CallSiteRewriter, type RewriterOptions, type RewriteRule } from './rewriter';
type LoaderCallback = (error: Error | null, content?: string, sourceMap?: unknown) => void;
/** The part of a webpack or Turbopack loader context that the loader uses. */
export interface LoaderContextLike<Options> {
    resourcePath: string;
    /** webpack 5 and Turbopack. */
    getOptions?(): Options;
    /** webpack 4. */
    query?: Options | string;
    async(): LoaderCallback | undefined;
    callback: LoaderCallback;
}
export type TransformLoader<Options> = (this: LoaderContextLike<Options>, source: string, inputMap?: unknown) => void;
/**
 * A webpack or Turbopack loader that runs a rewriter on every module it
 * gets. A module that the rewriter cannot handle passes through unchanged.
 *
 * @param rewriterFor called for every module. Turbopack makes a loader
 * context per module, so the caller keeps the rewriter between calls.
 */
export declare function createTransformLoader<Options>(rewriterFor: (options: Options) => CallSiteRewriter | undefined): TransformLoader<Options>;
/** The options that {@link createTransformLoaderRule} gives to the loader. */
export interface TransformLoaderOptions {
    rewriter?: CallSiteRewriter;
}
export interface TransformLoaderRule {
    test?: RegExp[];
    enforce: 'pre';
    use: [{
        loader: string;
        options: TransformLoaderOptions;
    }];
}
/**
 * A webpack module rule that runs the rules on every module, in one pass.
 * Returns `undefined` without rules.
 *
 * @param loader path of a module whose default export is
 * `createTransformLoader<TransformLoaderOptions>(options => options.rewriter)`
 */
export declare function createTransformLoaderRule(loader: string, rules: RewriteRule[], options?: RewriterOptions): TransformLoaderRule | undefined;
export {};
//# sourceMappingURL=transform-loader.d.ts.map