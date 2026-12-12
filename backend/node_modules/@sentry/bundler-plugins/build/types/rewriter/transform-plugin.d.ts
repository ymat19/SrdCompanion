import { type PluginContextLike, type RewriteOutput, type RewriterOptions, type RewriteRule, type TransformMeta } from './rewriter';
type TransformHook = (this: PluginContextLike | void, code: string, id: string, meta?: TransformMeta) => RewriteOutput | null | Promise<RewriteOutput | null>;
export interface TransformPlugin {
    name: string;
    enforce?: 'pre';
    transform: TransformHook | {
        filter?: {
            id: RegExp[];
        };
        handler: TransformHook;
    };
}
/**
 * A Rollup or Vite plugin that runs the rules on every module, in one pass.
 * Returns `undefined` without rules.
 */
export declare function createTransformPlugin(buildTool: 'rollup' | 'vite', rules: RewriteRule[], options?: RewriterOptions): TransformPlugin | undefined;
export {};
//# sourceMappingURL=transform-plugin.d.ts.map