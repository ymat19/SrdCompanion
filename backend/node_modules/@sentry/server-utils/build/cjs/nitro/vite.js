Object.defineProperty(exports, Symbol.toStringTag, { value: "Module" });
const require_module = require("../chunks/module.js");
// src/nitro/vite.ts
/**
* The Vite plugins that set up Sentry in a Nitro app (`nitro/vite`). They have no Vite hooks, only the `nitro` module
* that `nitro/vite` installs, so every other Vite build ignores them.
*/
function sentryNitroVitePlugins(options) {
	return [sentryNitroVitePlugin(options), sentryNitroSourceMapsVitePlugin()];
}
/**
* `nitro/vite` installs the `nitro` module of every Vite plugin. The other Sentry Vite plugins transform the code and
* upload the source maps of every environment, including Nitro's, so the module only turns on the tracing channels
* and registers the runtime plugin.
*/
function sentryNitroVitePlugin(options = {}) {
	return {
		name: "sentry-nitro",
		nitro: require_module.createSentryNitroModule({ serverConfigFile: options.serverConfigFile }, { installedBy: "vite" })
	};
}
/**
* Lets Vite's `build.sourcemap` control the source maps of Nitro's environments, so the Vite plugin turns on hidden
* source maps there and uploads them like for every other environment.
*
* `nitro/vite` sets the `build.sourcemap` of its environments to Nitro's `sourcemap` option, `false` by default,
* which overrides Vite's `build.sourcemap`. Unless a Nitro config source sets it, the option is unset, so the
* environments inherit Vite's setting.
*
* When a Nitro config source does set it, Nitro removes `sourcesContent` from the source maps, and `mappings` from
* maps with only `node_modules` sources, unless `experimental.sourcemapMinify` is `false`.
*/
function sentryNitroSourceMapsVitePlugin() {
	return {
		name: "sentry-nitro-source-maps",
		apply: "build",
		nitro: {
			name: "sentry-source-maps",
			setup(nitro) {
				nitro.options.experimental.sourcemapMinify = false;
				const layers = nitro.options._c12?.layers;
				if (layers && !layers.some((layer) => hasNitroSourceMapSetting(layer.config))) nitro.options.sourcemap = void 0;
			}
		}
	};
}
function hasNitroSourceMapSetting(config) {
	return [
		config?.sourcemap,
		config?.rollupConfig?.output?.sourcemap,
		config?.rolldownConfig?.output?.sourcemap
	].some((setting) => setting !== void 0);
}
exports.sentryNitroVitePlugins = sentryNitroVitePlugins;

//# sourceMappingURL=vite.js.map