import "../rewriter/index.js";
import { createCallSiteRewriter } from "../rewriter/rewriter.js";
import { componentAnnotationRule } from "./component-annotation-oxc.js";
// src/core/component-annotate-hooks.ts
/** The SDKs do not call this. It stays for users of `@sentry/bundler-plugins/core`. */
function createComponentNameAnnotateHooks(ignoredComponents, injectIntoHtml, options = {}) {
	const rewriter = createCallSiteRewriter([componentAnnotationRule({
		ignoredComponents,
		injectIntoHtml
	})], {
		logger: options.logger,
		mapNames: true
	});
	return { async transform(code, id, meta) {
		return rewriter.transform(code, id, void 0, meta);
	} };
}
export { createComponentNameAnnotateHooks };

//# sourceMappingURL=component-annotate-hooks.js.map