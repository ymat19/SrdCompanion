const require_rewriter = require("./rewriter.js");
// src/rewriter/transform-plugin.ts
/**
* A Rollup or Vite plugin that runs the rules on every module, in one pass.
* Returns `undefined` without rules.
*/
function createTransformPlugin(buildTool, rules, options) {
	if (rules.length === 0) return void 0;
	const rewriter = require_rewriter.createCallSiteRewriter(rules, options);
	const handler = function(code, id, meta) {
		return rewriter.transform(code, id, this ?? void 0, meta);
	};
	const name = `sentry-${buildTool}-transform`;
	if (buildTool === "rollup") return {
		name,
		transform: handler
	};
	const ids = rules.map((rule) => rule.include.id).filter((id) => id !== void 0);
	const filter = ids.length === rules.length ? { id: ids } : void 0;
	return {
		name,
		enforce: "pre",
		transform: {
			...filter && { filter },
			handler
		}
	};
}
exports.createTransformPlugin = createTransformPlugin;

//# sourceMappingURL=transform-plugin.js.map