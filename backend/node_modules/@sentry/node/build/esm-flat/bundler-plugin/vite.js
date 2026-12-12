import { sentryVitePlugin as sentryVitePlugin$1 } from "@sentry/bundler-plugins/vite";
import { sentryOrchestrionPlugin } from "@sentry/server-utils/orchestrion/vite";
import { sentryNitroVitePlugins } from "@sentry/server-utils/nitro/vite";
// src/bundler-plugin/vite.ts
/**
* Vite plugin that bundles the Sentry Vite bundler plugin (source maps, release
* injection, bundle size optimizations, …) together with the code
* transformer (build-time `diagnostics_channel` instrumentation for Node
* libraries).
*
* It is a drop-in replacement for `@sentry/bundler-plugins/vite` and accepts the
* same options.
*
* In a Nitro app (`nitro/vite`), it also sets up Sentry on the Nitro server, so the app needs no `sentryNitro()`
* module in its Nitro config.
*
* @example
* ```ts
* // vite.config.ts
* import { sentryVitePlugin } from '@sentry/node/vite';
* export default { plugins: [sentryVitePlugin({ org: '…', project: '…' })] };
* ```
*/
function sentryVitePlugin(options) {
	return [
		...sentryVitePlugin$1(options),
		sentryOrchestrionPlugin(options),
		...sentryNitroVitePlugins(options?.nitro)
	];
}
export { sentryVitePlugin };

//# sourceMappingURL=vite.js.map