const require_runtime = require("../_virtual/_rolldown/runtime.js");
let fs = require("fs");
let _sentry_core_server = require("@sentry/core/server");
fs = require_runtime.__toESM(fs);
// src/core/installed-modules.ts
/**
* The dependencies of the app at `root`, with the exact version installed in `node_modules` where it resolves and
* the declared range otherwise.
*/
function getInstalledModules(root) {
	return (0, _sentry_core_server.collectInstalledModules)({
		readFile: (filePath) => fs.existsSync(filePath) ? fs.readFileSync(filePath, "utf8") : void 0,
		cwd: root
	});
}
/**
* Plugin options for frameworks that add the plugin although the user turned source maps off. For now they turn off
* everything except injecting module versions: no source map upload, deletion or debug IDs, no release creation or
* injection, and no telemetry.
*/
function getDisabledSourcemapsOptions(options = {}) {
	return {
		...options,
		telemetry: false,
		sourcemaps: {
			upload: false,
			injectDebugIds: false
		},
		release: {
			inject: false,
			create: false,
			finalize: false,
			setCommits: false,
			deploy: false
		}
	};
}
exports.getDisabledSourcemapsOptions = getDisabledSourcemapsOptions;
exports.getInstalledModules = getInstalledModules;

//# sourceMappingURL=installed-modules.js.map