import { type RewriteOutput, type TransformMeta } from '../rewriter';
import type { Logger } from './logger';
/** The SDKs do not call this. It stays for users of `@sentry/bundler-plugins/core`. */
export declare function createComponentNameAnnotateHooks(ignoredComponents: string[], injectIntoHtml: boolean, options?: {
    logger?: Logger;
}): {
    transform(this: void, code: string, id: string, meta?: TransformMeta): Promise<RewriteOutput | null>;
};
//# sourceMappingURL=component-annotate-hooks.d.ts.map