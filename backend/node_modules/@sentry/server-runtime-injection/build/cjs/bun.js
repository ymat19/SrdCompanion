Object.defineProperty(exports, Symbol.toStringTag, { value: "Module" });
let _sentry_core = require("@sentry/core");
let node_fs = require("node:fs");
let node_path = require("node:path");
let node_url = require("node:url");
let _sentry_server_utils_orchestrion_config = require("@sentry/server-utils/orchestrion/config");
const require_hook = require("./chunks/hook.js");
const require_register = require("./register.js");
// src/bun.ts
var import_code_transformer = require_hook.require_code_transformer();
var import_diagnostics = require_hook.require_diagnostics();
var import_get_package_version = /* @__PURE__ */ require_hook.__toESM(require_hook.require_get_package_version());
const PACKAGE_FILE_REGEXP = /^(.*[/\\]node_modules[/\\]((?:@[^/\\]+[/\\])?[^/\\]+))[/\\](.+)$/;
/**
* Before Bun 1.4.6, a CommonJS module returned by a runtime `onLoad` plugin loses its named
* exports, so the transformed modules fail to load. See https://github.com/oven-sh/bun/issues/19279
*/
function hasBunRuntimePlugins(bunVersion) {
	const { major = 0, minor = 0, patch = 0 } = (0, _sentry_core.parseSemver)(bunVersion);
	return major > 1 || major === 1 && (minor > 4 || minor === 4 && patch >= 6);
}
/**
* Registers the diagnostics-channel injection for `bun run`. Bun runs no Node module hooks, so the
* transform runs in a runtime `Bun.plugin()`, and each module it transforms reports itself through
* the same diagnostics hook as on Node.
*
* `@sentry/bun` calls this in `init()`, where it only reaches modules imported after `init()`, and
* in its `@sentry/bun/import` preload, which also reaches the static imports of the entry module.
* It does nothing outside of Bun, before Bun 1.4.6, and after the first call.
*/
function registerBunRuntimeInjection() {
	const marker = _sentry_core.GLOBAL_OBJ.__SENTRY_ORCHESTRION__ ?? (_sentry_core.GLOBAL_OBJ.__SENTRY_ORCHESTRION__ = {});
	const bun = globalThis.Bun;
	if (!bun || marker.runtime || marker.runtimeUnavailable) return;
	if (!hasBunRuntimePlugins(bun.version)) {
		marker.runtimeUnavailable = true;
		_sentry_core.debug.log("This Bun version cannot instrument modules at runtime; skipping diagnostics-channel injection.");
		return;
	}
	try {
		require_register.installDiagnosticsHook();
		registerBunPlugin(bun);
	} catch (error) {
		marker.runtimeUnavailable = true;
		_sentry_core.debug.warn("Failed to register diagnostics-channel injection via Bun.plugin():", error);
		return;
	}
	marker.runtime = marker.runtime || [];
	_sentry_core.debug.log("Registered diagnostics-channel injection via Bun.plugin()");
}
function registerBunPlugin(bun) {
	const matcher = (0, import_code_transformer.create)(_sentry_server_utils_orchestrion_config.SENTRY_RUNTIME_INSTRUMENTATIONS);
	const names = [...new Set(_sentry_server_utils_orchestrion_config.SENTRY_RUNTIME_INSTRUMENTATIONS.map((config) => config.module.name))].map((name) => name.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"));
	const filter = new RegExp(`node_modules[/\\\\](?:${names.join("|")})[/\\\\].*\\.[cm]?js$`);
	bun.plugin({
		name: "sentry-orchestrion",
		setup(build) {
			build.onLoad({ filter }, ({ path }) => {
				const url = (0, node_url.pathToFileURL)(path).href;
				let moduleName;
				try {
					const [, dir, name, file] = PACKAGE_FILE_REGEXP.exec(path) ?? [];
					const transformer = dir && name && file ? matcher.getTransformer(name.replace(/\\/g, "/"), (0, import_get_package_version.default)(dir), file.replace(/\\/g, "/")) : void 0;
					if (!transformer) return;
					moduleName = transformer.moduleName;
					const moduleType = path.endsWith(".mjs") || !path.endsWith(".cjs") && require_register.getPackageType((0, node_path.dirname)(path)) === "module" ? "esm" : "cjs";
					const { code } = transformer.transform((0, node_fs.readFileSync)(path, "utf8"), moduleType);
					(0, import_diagnostics.emitDiagnostics)({
						url,
						moduleName
					});
					return {
						contents: code,
						loader: "js"
					};
				} catch (error) {
					if (moduleName) (0, import_diagnostics.emitDiagnostics)({
						url,
						moduleName,
						error
					});
					else _sentry_core.debug.warn(`[instrumentation] could not match ${path} to an instrumentation:`, error);
					return;
				}
			});
		}
	});
}
exports.registerBunRuntimeInjection = registerBunRuntimeInjection;

//# sourceMappingURL=bun.js.map