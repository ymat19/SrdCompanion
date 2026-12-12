const require_runtime = require("../_virtual/_rolldown/runtime.js");
let path = require("path");
let fs = require("fs");
let os = require("os");
let crypto = require("crypto");
let child_process = require("child_process");
let magic_string = require("magic-string");
let _sentry_core_server = require("@sentry/core/server");
let _sentry_core = require("@sentry/core");
path = require_runtime.__toESM(path);
fs = require_runtime.__toESM(fs);
os = require_runtime.__toESM(os);
crypto = require_runtime.__toESM(crypto);
child_process = require_runtime.__toESM(child_process);
magic_string = require_runtime.__toESM(magic_string);
// src/core/utils.ts
/**
* Checks whether the given input is already an array, and if it isn't, wraps it in one.
*
* @param maybeArray Input to turn into an array, if necessary
* @returns The input, if already an array, or an array with the input as the only element, if not
*/
function arrayify(maybeArray) {
	return Array.isArray(maybeArray) ? maybeArray : [maybeArray];
}
/**
* Get the closes package.json from a given starting point upwards.
* This handles a few edge cases:
* * Check if a given file package.json appears to be an actual NPM package.json file
* * Stop at the home dir, to avoid looking too deeply
*/
function getPackageJson({ cwd, stopAt } = {}) {
	return lookupPackageJson(cwd ?? process.cwd(), path.default.normalize(stopAt ?? os.default.homedir()));
}
function parseMajorVersion(ver) {
	let version = ver;
	if (version.startsWith("v")) version = version.slice(1);
	const match = version.match(/^[\^~]?(\d+)(\.\d+)?(\.\d+)?(-.+)?/);
	if (match) return parseInt(match[1], 10);
	const coerced = parseInt(version, 10);
	if (!Number.isNaN(coerced)) return coerced;
	const gteLteMatch = version.match(/^[<>]=\s*(\d+)(\.\d+)?(\.\d+)?(-.+)?/);
	if (gteLteMatch) return parseInt(gteLteMatch[1], 10);
	const ltMatch = version.match(/^<\s*(\d+)(\.\d+)?(\.\d+)?(-.+)?/);
	if (ltMatch) {
		const major = parseInt(ltMatch[1], 10);
		if (typeof ltMatch[2] === "string" && parseInt(ltMatch[2].slice(1), 10) > 0 || typeof ltMatch[3] === "string" && parseInt(ltMatch[3].slice(1), 10) > 0) return major;
		return major - 1;
	}
	const gtMatch = version.match(/^>\s*(\d+)(\.\d+)?(\.\d+)?(-.+)?/);
	if (gtMatch) return parseInt(gtMatch[1], 10);
}
const PACKAGES_TO_INCLUDE_VERSION = [
	"react",
	"@angular/core",
	"vue",
	"ember-source",
	"svelte",
	"@sveltejs/kit",
	"webpack",
	"vite",
	"gatsby",
	"next",
	"remix",
	"rollup",
	"esbuild"
];
function getDependencies(packageJson) {
	const dependencies = Object.assign({}, packageJson["devDependencies"] ?? {}, packageJson["dependencies"] ?? {});
	const deps = Object.keys(dependencies).sort();
	return {
		deps,
		depsVersions: deps.reduce((depsVersions, depName) => {
			if (PACKAGES_TO_INCLUDE_VERSION.includes(depName)) {
				const majorVersion = parseMajorVersion(dependencies[depName]);
				if (majorVersion) depsVersions[depName] = majorVersion;
			}
			return depsVersions;
		}, {})
	};
}
function findPackageJson(cwd, stopAt) {
	let dirName = path.default.resolve(cwd);
	for (;;) {
		if (path.default.normalize(dirName) === stopAt) return;
		const jsonPath = path.default.join(dirName, "package.json");
		if (fs.default.existsSync(jsonPath)) return jsonPath;
		const parentDirName = path.default.dirname(dirName);
		if (parentDirName === dirName) return;
		dirName = parentDirName;
	}
}
function lookupPackageJson(cwd, stopAt) {
	const jsonPath = findPackageJson(cwd, stopAt);
	if (!jsonPath) return;
	try {
		const jsonStr = fs.default.readFileSync(jsonPath, "utf8");
		const json = JSON.parse(jsonStr);
		if ("name" in json || "private" in json) return json;
	} catch {}
	return lookupPackageJson(path.default.dirname(path.default.resolve(`${jsonPath}/..`)), stopAt);
}
/**
* Deterministically hashes a string and turns the hash into a uuid.
*/
function stringToUUID(str) {
	const sha256Hash = crypto.default.createHash("sha256").update(str).digest("hex");
	const v4variant = [
		"8",
		"9",
		"a",
		"b"
	][sha256Hash.substring(16, 17).charCodeAt(0) % 4];
	return `${sha256Hash.substring(0, 8)}-${sha256Hash.substring(8, 12)}-4${sha256Hash.substring(13, 16)}-${v4variant}${sha256Hash.substring(17, 20)}-${sha256Hash.substring(20, 32)}`.toLowerCase();
}
function gitRevision() {
	let gitRevision;
	try {
		gitRevision = child_process.default.execSync("git rev-parse HEAD", {
			stdio: [
				"ignore",
				"pipe",
				"ignore"
			],
			windowsHide: true
		}).toString().trim();
	} catch {}
	return gitRevision;
}
const CI_REPOSITORY_ENV_VARS = [
	"GITHUB_REPOSITORY",
	"CI_PROJECT_PATH",
	"BITBUCKET_REPO_FULL_NAME",
	"RENDER_GIT_REPO_SLUG",
	"RAILWAY_GIT_REPO_NAME",
	"CIRCLE_PROJECT_REPONAME",
	"BUILDKITE_REPO",
	"BUILD_REPOSITORY_URI"
];
/**
* Whether commit association can find the repository: from the given git remote, or from CI variables.
*/
function canAutoDetectRepository(remote = "origin") {
	if (CI_REPOSITORY_ENV_VARS.some((name) => process.env[name]) || process.env["NETLIFY"] && process.env["REPOSITORY_URL"]) return true;
	try {
		child_process.default.execFileSync("git", [
			"remote",
			"get-url",
			remote
		], {
			stdio: "ignore",
			windowsHide: true
		});
		return true;
	} catch {
		return false;
	}
}
/**
* Reads the `owner/repo` path of a git remote, e.g. `getsentry/sentry-javascript` for
* `git@github.com:getsentry/sentry-javascript.git`.
*/
function getGitRemoteRepository(remote) {
	let url;
	try {
		url = child_process.default.execFileSync("git", [
			"remote",
			"get-url",
			remote
		], {
			stdio: [
				"ignore",
				"pipe",
				"ignore"
			],
			windowsHide: true
		}).toString().trim();
	} catch {
		return;
	}
	let repoPath;
	try {
		repoPath = new URL(url).pathname;
	} catch {
		repoPath = url.slice(url.indexOf(":") + 1);
	}
	const repository = repoPath.replace(/^\/+|\/+$/g, "").replace(/\.git$/, "");
	return repository.includes("/") ? repository : void 0;
}
/**
* Tries to guess a release name based on environmental data.
*/
function determineReleaseName() {
	return (0, _sentry_core_server._INTERNAL_getReleaseFromCommitEnv)(warnAboutPlaceholderCommitEnvVar) || gitRevision();
}
/**
* Resolves the release name the way the bundler plugins do: the configured name, then the `SENTRY_RELEASE`
* environment variable, then a name detected from CI environment variables or git.
*
* Framework SDKs that pass the release to the SDK at runtime use this to get the same name the plugin uses.
*/
function resolveReleaseName(name) {
	return name ?? process.env["SENTRY_RELEASE"] ?? determineReleaseName();
}
const warnedPlaceholderEnvVars = /* @__PURE__ */ new Set();
function warnAboutPlaceholderCommitEnvVar(name) {
	if (warnedPlaceholderEnvVars.has(name)) return;
	warnedPlaceholderEnvVars.add(name);
	console.warn(`[@sentry/bundler-plugins] Ignoring the ${name} environment variable as a release name, because its value is its own name. Set the release explicitly, or fix the variable in your build environment.`);
}
/**
* Reads an environment variable that should hold a commit SHA, ignoring a value that is the
* variable's own name. See `_INTERNAL_readCommitEnvVar` in `@sentry/core/server`.
*/
function readCommitEnvVar(name) {
	return (0, _sentry_core_server._INTERNAL_readCommitEnvVar)(name, warnAboutPlaceholderCommitEnvVar);
}
/**
* Generates code for the global injector which is responsible for setting the global
* `SENTRY_RELEASE` & `SENTRY_BUILD_INFO` variables.
*/
function generateReleaseInjectorCode({ release, injectBuildInformation }) {
	let code = `e.SENTRY_RELEASE={id:${(0, _sentry_core.stringifyForCodeInjection)(release)}};`;
	if (injectBuildInformation) {
		const buildInfo = getBuildInformation();
		code += `e.SENTRY_BUILD_INFO=${(0, _sentry_core.stringifyForCodeInjection)(buildInfo)};`;
	}
	return new CodeInjection(code);
}
function generateModuleMetadataInjectorCode(metadata) {
	return new CodeInjection(`e._sentryModuleMetadata=e._sentryModuleMetadata||{},e._sentryModuleMetadata[(new e.Error).stack]=function(e){for(var n=1;n<arguments.length;n++){var a=arguments[n];if(null!=a)for(var t in a)a.hasOwnProperty(t)&&(e[t]=a[t])}return e}({},e._sentryModuleMetadata[(new e.Error).stack],${(0, _sentry_core.stringifyForCodeInjection)(metadata)});`);
}
function getBuildInformation() {
	const packageJson = getPackageJson();
	const { deps, depsVersions } = packageJson ? getDependencies(packageJson) : {
		deps: [],
		depsVersions: {}
	};
	return {
		deps,
		depsVersions,
		nodeVersion: parseMajorVersion(process.version)
	};
}
function stripQueryAndHashFromPath(path) {
	return path.split("?")[0].split("#")[0];
}
/** The placeholder that the Node SDK's `modulesIntegration` reads the module versions from. */
const SERVER_MODULES_PLACEHOLDER = "__SENTRY_SERVER_MODULES__";
/** The `define` entry that replaces the module versions placeholder, for bundlers with `define` support. */
function getServerModulesDefinition(serverModules) {
	return { [SERVER_MODULES_PLACEHOLDER]: (0, _sentry_core.stringifyForCodeInjection)(serverModules) };
}
/** The replacement for the module versions placeholder in plain code, where the object needs parentheses. */
function getServerModulesReplacement(serverModules) {
	return { [SERVER_MODULES_PLACEHOLDER]: `(${(0, _sentry_core.stringifyForCodeInjection)(serverModules)})` };
}
/** The boolean flags as code, such as `'false'`. Flags without a value are left out. */
function getBooleanFlagReplacements(replacementValues) {
	const replacements = {};
	Object.keys(replacementValues).forEach((key) => {
		const value = replacementValues[key];
		if (typeof value === "boolean") replacements[key] = JSON.stringify(value);
	});
	return replacements;
}
/** Replaces every occurrence of each key of `replacements` in `code` with its value. */
function replaceInCode(code, replacements) {
	const ms = new magic_string.default(code);
	Object.keys(replacements).forEach((key) => {
		ms.replaceAll(key, replacements[key]);
	});
	if (ms.hasChanged()) return {
		code: ms.toString(),
		map: ms.generateMap({ hires: "boundary" })
	};
	return null;
}
function replaceBooleanFlagsInCode(code, replacementValues) {
	return replaceInCode(code, getBooleanFlagReplacements(replacementValues));
}
function getTurborepoEnvPassthroughWarning(envVarName) {
	return process.env["TURBO_HASH"] ? `\nYou seem to be using Turborepo, did you forget to put ${envVarName} in \`passThroughEnv\`? https://turbo.build/repo/docs/reference/configuration#passthroughenv` : "";
}
/**
* Gets the projects from the project option. This might be a single project or an array of projects.
*/
function getProjects(project) {
	if (Array.isArray(project)) return project;
	if (project) return [project];
}
/**
* Checks if a chunk contains only import/export statements and no substantial code.
*
* In Vite MPA (multi-page application) mode, HTML entry points create "facade" chunks
* that only contain import statements to load shared modules. These should not have
* Sentry code injected. However, in SPA mode, the main bundle also has an HTML facade
* but contains substantial application code that SHOULD have debug IDs injected.
*
* @ref https://github.com/getsentry/sentry-javascript-bundler-plugins/issues/829
* @ref https://github.com/getsentry/sentry-javascript-bundler-plugins/issues/839
*/
function containsOnlyImports(code) {
	return code.replace(/^\s*import\s+(?:'[^'\n]*'|"[^"\n]*"|`[^`\n]*`)[\s;]*$/gm, "").replace(/^\s*import\b[^'"`\n]*\bfrom\s+(?:'[^'\n]*'|"[^"\n]*"|`[^`\n]*`)[\s;]*$/gm, "").replace(/^\s*export\b[^'"`\n]*\bfrom\s+(?:'[^'\n]*'|"[^"\n]*"|`[^`\n]*`)[\s;]*$/gm, "").replace(/\/\*[\s\S]*?\*\//g, "").replace(/\/\/.*$/gm, "").replace(/["']use strict["']\s*;?/g, "").trim().length === 0;
}
var CodeInjection = class CodeInjection {
	constructor(body = "") {
		this.body = body;
		this.header = `!function(){try{var e="undefined"!=typeof globalThis?globalThis:"undefined"!=typeof window?window:"undefined"!=typeof global?global:"undefined"!=typeof self?self:{};`;
		this.footer = "}catch(e){}}();";
	}
	code() {
		if (this.isEmpty()) return "";
		return this.header + this.body + this.footer;
	}
	isEmpty() {
		return this.body.length === 0;
	}
	append(code) {
		if (code instanceof CodeInjection) this.body += code.body;
		else this.body += code;
	}
	clear() {
		this.body = "";
	}
	clone() {
		return new CodeInjection(this.body);
	}
};
exports.CodeInjection = CodeInjection;
exports.SERVER_MODULES_PLACEHOLDER = SERVER_MODULES_PLACEHOLDER;
exports.arrayify = arrayify;
exports.canAutoDetectRepository = canAutoDetectRepository;
exports.containsOnlyImports = containsOnlyImports;
exports.determineReleaseName = determineReleaseName;
exports.generateModuleMetadataInjectorCode = generateModuleMetadataInjectorCode;
exports.generateReleaseInjectorCode = generateReleaseInjectorCode;
exports.getBuildInformation = getBuildInformation;
exports.getDependencies = getDependencies;
exports.getGitRemoteRepository = getGitRemoteRepository;
exports.getPackageJson = getPackageJson;
exports.getProjects = getProjects;
exports.getServerModulesDefinition = getServerModulesDefinition;
exports.getServerModulesReplacement = getServerModulesReplacement;
exports.getTurborepoEnvPassthroughWarning = getTurborepoEnvPassthroughWarning;
exports.gitRevision = gitRevision;
exports.parseMajorVersion = parseMajorVersion;
exports.readCommitEnvVar = readCommitEnvVar;
exports.replaceBooleanFlagsInCode = replaceBooleanFlagsInCode;
exports.replaceInCode = replaceInCode;
exports.resolveReleaseName = resolveReleaseName;
exports.stringToUUID = stringToUUID;
exports.stripQueryAndHashFromPath = stripQueryAndHashFromPath;

//# sourceMappingURL=utils.js.map