import type { RewriteRule } from '../rewriter';
type FlagValues = Record<string, boolean | undefined>;
/**
 * Vite replaces the flags itself, through `define`. Rollup has no
 * `define`, so a rule replaces them.
 */
export declare function createFlagReplacement(buildTool: 'rollup' | 'vite', replacementValues: FlagValues): {
    hooks: {
        config?: () => {
            define: FlagValues;
        };
    };
    rules: RewriteRule[];
};
export {};
//# sourceMappingURL=flag-replacement.d.ts.map