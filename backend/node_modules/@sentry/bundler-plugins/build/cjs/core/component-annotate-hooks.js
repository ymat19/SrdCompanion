require("../rewriter/index.js");
const require_rewriter = require("../rewriter/rewriter.js");
const require_component_annotation_oxc = require("./component-annotation-oxc.js");
// src/core/component-annotate-hooks.ts
/** The SDKs do not call this. It stays for users of `@sentry/bundler-plugins/core`. */
function createComponentNameAnnotateHooks(ignoredComponents, injectIntoHtml, options = {}) {
	const rewriter = require_rewriter.createCallSiteRewriter([require_component_annotation_oxc.componentAnnotationRule({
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
exports.createComponentNameAnnotateHooks = createComponentNameAnnotateHooks;

//# sourceMappingURL=component-annotate-hooks.js.map