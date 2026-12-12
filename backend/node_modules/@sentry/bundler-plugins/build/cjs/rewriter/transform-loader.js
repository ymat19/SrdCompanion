const require_rewriter = require("./rewriter.js");
// src/rewriter/transform-loader.ts
/**
* A webpack or Turbopack loader that runs a rewriter on every module it
* gets. A module that the rewriter cannot handle passes through unchanged.
*
* @param rewriterFor called for every module. Turbopack makes a loader
* context per module, so the caller keeps the rewriter between calls.
*/
function createTransformLoader(rewriterFor) {
	return function(source, inputMap) {
		const callback = this.async() ?? this.callback;
		const passThrough = () => callback(null, source, inputMap);
		const finish = (output) => output ? callback(null, output.code, output.map ?? inputMap) : passThrough();
		let output;
		try {
			output = rewriterFor(this.getOptions ? this.getOptions() : this.query)?.transform(source, this.resourcePath);
		} catch {
			return passThrough();
		}
		if (output instanceof Promise) output.then(finish, passThrough);
		else finish(output);
	};
}
/**
* A webpack module rule that runs the rules on every module, in one pass.
* Returns `undefined` without rules.
*
* @param loader path of a module whose default export is
* `createTransformLoader<TransformLoaderOptions>(options => options.rewriter)`
*/
function createTransformLoaderRule(loader, rules, options) {
	if (rules.length === 0) return void 0;
	const rewriter = require_rewriter.createCallSiteRewriter(rules, {
		mapNames: true,
		...options
	});
	const ids = rules.map((rule) => rule.include.id).filter((id) => id !== void 0);
	const test = ids.length === rules.length ? ids : void 0;
	return {
		...test && { test },
		enforce: "pre",
		use: [{
			loader,
			options: { rewriter }
		}]
	};
}
exports.createTransformLoader = createTransformLoader;
exports.createTransformLoaderRule = createTransformLoaderRule;

//# sourceMappingURL=transform-loader.js.map