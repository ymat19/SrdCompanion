const require_runtime = require("../_virtual/_rolldown/runtime.js");
let fs = require("fs");
let path = require("path");
let util = require("util");
const require_utils = require("./utils.js");
fs = require_runtime.__toESM(fs);
path = require_runtime.__toESM(path);
// src/core/upload-credentials.ts
/** The variables in `.env.sentry-build-plugin`, or `undefined` when the file does not exist. */
function readSentryBuildPluginEnvFile() {
	try {
		const dotenvFile = fs.readFileSync(path.join(process.cwd(), ".env.sentry-build-plugin"), "utf-8");
		return (0, util.parseEnv)(dotenvFile);
	} catch (e) {
		if (typeof e === "object" && e && "code" in e && e.code !== "ENOENT") throw e;
		return;
	}
}
/** Reads `SENTRY_PROJECT`, which holds one project or a comma-separated list. */
function parseProjectEnvVar(value) {
	return value?.includes(",") ? value.split(",").map((p) => p.trim()) : value;
}
/** The first credential the upload needs that is missing. */
function getMissingUploadCredential({ authToken, org, project }) {
	if (!authToken) return "no-auth-token";
	if (!org && !authToken.startsWith("sntrys_")) return "no-org";
	if (!require_utils.getProjects(project)?.[0]) return "no-project";
}
/**
* Whether the plugin has the credentials to upload source maps. It reads the same environment
* variables and `.env.sentry-build-plugin` file as the plugin, so SDKs can call it before they
* create the plugin.
*/
function hasSourceMapUploadCredentials(options) {
	const envFile = readSentryBuildPluginEnvFile();
	const env = (name) => envFile?.[name] ?? process.env[name];
	return getMissingUploadCredential({
		authToken: options?.authToken ?? env("SENTRY_AUTH_TOKEN"),
		org: options?.org ?? env("SENTRY_ORG"),
		project: options?.project ?? parseProjectEnvVar(env("SENTRY_PROJECT"))
	}) === void 0;
}
exports.getMissingUploadCredential = getMissingUploadCredential;
exports.hasSourceMapUploadCredentials = hasSourceMapUploadCredentials;
exports.parseProjectEnvVar = parseProjectEnvVar;
exports.readSentryBuildPluginEnvFile = readSentryBuildPluginEnvFile;

//# sourceMappingURL=upload-credentials.js.map