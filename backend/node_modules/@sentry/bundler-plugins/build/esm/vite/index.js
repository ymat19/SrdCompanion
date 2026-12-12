import "../_virtual/_rolldown/runtime.js";
import { _createRollupPluginInternals } from "../rollup/index.js";
import { createRequire } from "node:module";
// src/vite/index.ts
function getViteMajorVersion() {
	try {
		return createRequire(import.meta.url)("vite").version?.split(".")[0];
	} catch {}
}
const sentryVitePlugin = (options) => {
	const { main, transform, post, moduleVersions } = _createRollupPluginInternals(options, "vite", getViteMajorVersion());
	const plugins = [{
		enforce: "pre",
		...main
	}];
	if (transform) plugins.push({
		enforce: "pre",
		...transform
	});
	if (moduleVersions) plugins.push({
		enforce: "pre",
		...moduleVersions
	});
	if (post) plugins.push({
		enforce: "post",
		...post
	});
	return plugins;
};
export { sentryVitePlugin };

//# sourceMappingURL=index.js.map