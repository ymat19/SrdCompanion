Object.defineProperty(exports, Symbol.toStringTag, { value: "Module" });
let _sentry_bundler_plugins_core = require("@sentry/bundler-plugins/core");
let _sentry_server_utils_nitro = require("@sentry/server-utils/nitro");
// src/nitro.ts
/**
* Nitro module that sets up Sentry for a Nitro app on Node.js. It imports `sentry.server.config.ts` before the
* app's other plugins, captures the errors of the app and its tasks, turns on Nitro's tracing channels, adds
* the build-time instrumentation of server-side dependencies, and uploads the server source maps.
*
* @example
* ```ts
* // nitro.config.ts
* import { sentryNitro } from '@sentry/node/nitro';
* export default defineNitroConfig({ modules: [sentryNitro({ org: '__ORG__', project: '__PROJECT__' })] });
*
* // sentry.server.config.ts
* import * as Sentry from '@sentry/node';
* Sentry.init({ dsn: '__DSN__', tracesSampleRate: 1 });
* ```
*/
function sentryNitro(options = {}) {
	return (0, _sentry_server_utils_nitro.createSentryNitroModule)(options, { createBuildPluginManager: _sentry_bundler_plugins_core.createSentryBuildPluginManager });
}
exports.sentryNitro = sentryNitro;

//# sourceMappingURL=nitro.js.map