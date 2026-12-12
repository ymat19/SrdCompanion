let _sentry_core = require("@sentry/core");
// src/rewriter/parse.ts
const PARSER_UNAVAILABLE_MESSAGE = "[@sentry/bundler-plugins] Could not load `oxc-parser` for this platform. Modules that need it will not be auto-instrumented.";
let oxc;
let warnedParserUnavailable = false;
const oxcLoaded = import("oxc-parser").then((module) => {
	oxc = module;
	return true;
}, () => {
	oxc = null;
	return false;
});
/** Resolves once `oxc-parser` has loaded or failed to load, with whether it is available. */
function loadParser() {
	return oxcLoaded;
}
function isParserLoading() {
	return oxc === void 0;
}
/** The source dialect a module id names by its extension. */
function langFromId(id) {
	const extension = /\.([cm]?[jt]sx?)$/.exec((0, _sentry_core.stripUrlQueryAndFragment)(id))?.[1] ?? "js";
	if (extension === "tsx") return "tsx";
	if (extension === "jsx") return "jsx";
	return extension.endsWith("ts") ? "ts" : "js";
}
/**
* The default {@link ModuleParser}, over `oxc-parser`. Throws when `oxc-parser`
* has not loaded; see {@link loadParser}.
*/
function parseModule(code, id, lang = langFromId(id)) {
	if (!oxc) {
		if (oxc === null && !warnedParserUnavailable) {
			warnedParserUnavailable = true;
			console.warn(PARSER_UNAVAILABLE_MESSAGE);
		}
		throw new Error(oxc === null ? PARSER_UNAVAILABLE_MESSAGE : "`oxc-parser` has not loaded yet");
	}
	const { program, errors } = oxc.parseSync(id, code, {
		lang,
		sourceType: "module",
		preserveParens: false
	});
	if (errors.length > 0) throw new Error(errors[0]?.message);
	return program;
}
/**
* A parser over Rolldown's own `this.parse`, which reads TypeScript when told
* the dialect. Rollup's `this.parse` cannot, so it is not used.
*/
function bundlerParser(context) {
	if (!context?.meta?.rolldownVersion || typeof context.parse !== "function") return void 0;
	return (code, id) => context.parse?.(code, {
		lang: langFromId(id),
		preserveParens: false
	});
}
exports.bundlerParser = bundlerParser;
exports.isParserLoading = isParserLoading;
exports.langFromId = langFromId;
exports.loadParser = loadParser;
exports.parseModule = parseModule;

//# sourceMappingURL=parse.js.map