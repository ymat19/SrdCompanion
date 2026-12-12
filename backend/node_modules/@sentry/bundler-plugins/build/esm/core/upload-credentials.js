import * as fs from "fs";
import * as path from "path";
import { parseEnv } from "util";
import { getProjects } from "./utils.js";
// src/core/upload-credentials.ts
/** The variables in `.env.sentry-build-plugin`, or `undefined` when the file does not exist. */
function readSentryBuildPluginEnvFile() {
	try {
		const dotenvFile = fs.readFileSync(path.join(process.cwd(), ".env.sentry-build-plugin"), "utf-8");
		return parseEnv(dotenvFile);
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
	if (!getProjects(project)?.[0]) return "no-project";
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
export { getMissingUploadCredential, hasSourceMapUploadCredentials, parseProjectEnvVar, readSentryBuildPluginEnvFile };

//# sourceMappingURL=upload-credentials.js.map