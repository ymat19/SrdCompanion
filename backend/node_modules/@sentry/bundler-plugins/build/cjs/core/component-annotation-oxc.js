const require_runtime = require("../_virtual/_rolldown/runtime.js");
let node_path = require("node:path");
let _sentry_core = require("@sentry/core");
const require_component_annotation_oxc_walk = require("./component-annotation-oxc-walk.js");
node_path = require_runtime.__toESM(node_path);
// src/core/component-annotation-oxc.ts
const JSX_FILE_REGEXP = /^[^?#]*\.[jt]sx(?:[?#]|$)/;
const NODE_MODULES_REGEXP = /^[^?#]*[\\/]node_modules[\\/]/;
const JSX_TAG_START_REGEXP = /<[$_\p{ID_Start}][$_\u200c\u200d\p{ID_Continue}.:-]*|<>/u;
function escapeAttributeValue(value) {
	return value.replace(/&/g, "&amp;").replace(/"/g, "&quot;");
}
function makeAttributeText(code, insertionOffset, attributes) {
	const previousCharIsWhitespace = insertionOffset > 0 && /\s/.test(code[insertionOffset - 1] ?? "");
	const prefix = previousCharIsWhitespace ? "" : " ";
	const suffix = previousCharIsWhitespace && code[insertionOffset] === "/" ? " " : "";
	return `${prefix}${attributes.map(([name, value]) => `${name}="${escapeAttributeValue(value)}"`).join(" ")}${suffix}`;
}
/** Adds the `data-sentry-*` attributes to the JSX of React components. */
function componentAnnotationRule(options) {
	return {
		name: "component-annotation",
		include: {
			id: JSX_FILE_REGEXP,
			exclude: NODE_MODULES_REGEXP,
			code: JSX_TAG_START_REGEXP
		},
		apply({ ast, code, id, state }) {
			const insertions = require_component_annotation_oxc_walk.collectOxcComponentAnnotationInsertions(code, ast, options.ignoredComponents ?? [], node_path.default.basename((0, _sentry_core.stripUrlQueryAndFragment)(id)), !!options.injectIntoHtml);
			for (const { offset, attributes } of insertions) state.insert(offset, makeAttributeText(code, offset, attributes));
		}
	};
}
exports.componentAnnotationRule = componentAnnotationRule;

//# sourceMappingURL=component-annotation-oxc.js.map