import "../_virtual/_rolldown/runtime.js";
import { CodeInjection, SERVER_MODULES_PLACEHOLDER, generateModuleMetadataInjectorCode, generateReleaseInjectorCode, getServerModulesReplacement, replaceInCode } from "../core/utils.js";
import { globFiles } from "../core/glob.js";
import { getCodeInjectionPosition } from "../core/get-code-injection-position.js";
import { getDebugIdSnippet, isInitialChunk, isJsFile, shouldSkipCodeInjection } from "../core/index.js";
import { createTransformPlugin } from "../rewriter/transform-plugin.js";
import { componentAnnotationRule } from "../core/component-annotation-oxc.js";
import { createDebugIdUploadFunction } from "../core/debug-id-upload.js";
import { getSourceMapFeatures } from "../core/sourcemap-settings.js";
import { createSentryBuildPluginManager } from "../core/build-plugin-manager.js";
import "../rewriter/index.js";
import MagicString from "magic-string";
import * as path from "node:path";
import { createRequire } from "node:module";
import { finalizeRolldownDebugIds, getDebugIdForChunk, hasExistingDebugID } from "./debug-id-injection.js";
import { createFlagReplacement } from "./flag-replacement.js";
import { stampDebugIds } from "./debug-id-stamping.js";
import { createSourceMapHandling } from "./source-map-handling.js";
import { createViteSourceMapHooks } from "../vite/source-map-hooks.js";
import { createViteReleaseHtmlInjection } from "../vite/release-html-injection.js";
// src/rollup/index.ts
const JS_MODULE_ID_FILTER = /\.[cm]?[jt]sx?(?:[?#].*)?$/;
function getRollupMajorVersion() {
	try {
		return createRequire(import.meta.url)("rollup").VERSION?.split(".")[0];
	} catch {}
}
function mayInjectModuleVersions(injectModuleVersions, buildTool) {
	return injectModuleVersions === true || buildTool === "vite" && injectModuleVersions !== false;
}
/**
* @ignore - internal plugin factory shared by the Rollup and Vite plugins.
*
* `main` carries injection, release creation and the upload. `transform` changes modules, and is
* only there when an option needs it. `post` runs last in `generateBundle`,
* copies chunks and their source maps into the upload staging folder and drops the map assets
* from the bundle, so the bundler never writes them.
*/
function _createRollupPluginInternals(userOptions = {}, buildTool, buildToolMajorVersion) {
	const sentryBuildPluginManager = createSentryBuildPluginManager(userOptions, {
		loggerPrefix: userOptions._metaOptions?.loggerPrefixOverride ?? `[sentry-${buildTool}-plugin]`,
		buildTool,
		buildToolMajorVersion: buildToolMajorVersion || getRollupMajorVersion()
	});
	const { logger, normalizedOptions: options, bundleSizeOptimizationReplacementValues: replacementValues, bundleMetadata, createDependencyOnBuildArtifacts } = sentryBuildPluginManager;
	if (options.disable) return {
		main: { name: "sentry-noop-plugin" },
		transform: void 0,
		post: void 0
	};
	if (process.cwd().match(/\\node_modules\\|\/node_modules\//)) logger.warn("Running Sentry plugin from within a `node_modules` folder. Some features may not work.");
	const freeGlobalDependencyOnBuildArtifacts = createDependencyOnBuildArtifacts();
	const upload = createDebugIdUploadFunction({ sentryBuildPluginManager });
	const { injectDebugIds, upload: uploadEnabled, stampEmittedFiles } = getSourceMapFeatures(options);
	const sourceMapHandling = createSourceMapHandling(sentryBuildPluginManager);
	const releaseInjectionCode = new CodeInjection();
	const chunkInjectionCode = new CodeInjection();
	if (!options.release.inject) logger.debug("Release injection disabled via `release.inject` option. Will not inject release.");
	else if (!options.release.name) logger.debug("No release name provided. Will not inject release. Please set the `release.name` option to identify your release.");
	else releaseInjectionCode.append(generateReleaseInjectorCode({
		release: options.release.name,
		injectBuildInformation: options._experiments.injectBuildInformation || false
	}));
	if (Object.keys(bundleMetadata).length > 0) chunkInjectionCode.append(generateModuleMetadataInjectorCode(bundleMetadata));
	const releaseHtmlInjection = options.release.inject === "html" && buildTool === "vite" && !releaseInjectionCode.isEmpty() ? createViteReleaseHtmlInjection(releaseInjectionCode, logger) : void 0;
	if (options.release.inject === "html" && buildTool === "rollup") logger.warn("`release.inject: 'html'` is not supported by the Rollup plugin, because Rollup does not emit HTML. Injecting the release into the startup chunks instead.");
	const flagReplacement = createFlagReplacement(buildTool, replacementValues);
	const annotation = options.reactComponentAnnotation;
	const transformPlugin = createTransformPlugin(buildTool, [...annotation?.enabled ? [componentAnnotationRule({
		ignoredComponents: annotation.ignoredComponents,
		injectIntoHtml: annotation._experimentalInjectIntoHtml
	})] : [], ...flagReplacement.rules], {
		logger,
		mapNames: !!annotation?.enabled
	});
	function buildStart(inputOptions) {
		releaseHtmlInjection?.buildStart(this, inputOptions);
		sentryBuildPluginManager.telemetry.emitBundlerPluginExecutionSignal().catch(() => {});
	}
	function renderChunk(code, chunk, _, meta) {
		if (!isJsFile(chunk.fileName)) return null;
		if (shouldSkipCodeInjection(code, chunk.facadeModuleId)) return null;
		const injectCode = new CodeInjection();
		if (!releaseHtmlInjection?.inHtml(this) && isInitialChunk(chunk, meta?.chunks)) injectCode.append(releaseInjectionCode);
		injectCode.append(chunkInjectionCode);
		if (injectDebugIds && !hasExistingDebugID(code)) {
			const debugId = getDebugIdForChunk(code, !!this?.meta?.rolldownVersion);
			injectCode.append(getDebugIdSnippet(debugId));
		}
		if (injectCode.isEmpty()) return null;
		const ms = meta?.magicString || new MagicString(code, { filename: chunk.fileName });
		const injectionPosition = getCodeInjectionPosition(code);
		const codeToInject = injectionPosition === code.length ? `\n${injectCode.code()}` : injectCode.code();
		ms.appendLeft(injectionPosition, codeToInject);
		if (ms?.constructor?.name === "BindingMagicString") return { code: ms };
		return {
			code: ms.toString(),
			map: ms.generateMap({
				file: chunk.fileName,
				hires: "boundary"
			})
		};
	}
	/**
	* Resolves Rolldown's placeholder debug IDs, then stamps debug IDs into the emitted chunks and
	* source maps.
	*
	* Without an upload the emitted artifacts get stamped here. Not in `renderChunk`: minifiers running
	* after it would strip the comment. Rollup computes `[hash]` file names before this hook, so only
	* plugins that hash the final assets afterwards (e.g. subresource integrity) see the stamped content.
	*/
	function generateBundle(_outputOptions, bundle) {
		if (this?.meta?.rolldownVersion) finalizeRolldownDebugIds(bundle);
		if (!stampEmittedFiles) return;
		stampDebugIds(bundle, true);
	}
	async function writeBundle(outputOptions, bundle) {
		const staging = await sourceMapHandling.takeStaging(outputOptions, bundle);
		let stagingHandedOver = false;
		try {
			await sentryBuildPluginManager.createRelease();
			if (uploadEnabled) {
				let buildArtifacts;
				if (outputOptions.dir) {
					const outputDir = outputOptions.dir;
					const JS_AND_MAP_PATTERNS = [
						"/**/*.js",
						"/**/*.mjs",
						"/**/*.cjs",
						"/**/*.js.map",
						"/**/*.mjs.map",
						"/**/*.cjs.map"
					].map((q) => `${q}?(\\?*)?(#*)`);
					buildArtifacts = await globFiles(JS_AND_MAP_PATTERNS, { root: outputDir });
				} else if (outputOptions.file) buildArtifacts = [outputOptions.file];
				else buildArtifacts = Object.keys(bundle ?? {}).map((asset) => path.join(path.resolve(), asset));
				stagingHandedOver = true;
				await upload(buildArtifacts, { staging });
			} else {
				stagingHandedOver = true;
				await staging?.discard();
			}
		} catch (e) {
			if (!stagingHandedOver) await staging?.keep("The source map upload did not run.");
			throw e;
		} finally {
			freeGlobalDependencyOnBuildArtifacts();
			await sentryBuildPluginManager.deleteArtifacts();
		}
	}
	const name = `sentry-${buildTool}-plugin`;
	const viteSourceMapHooks = buildTool === "vite" ? createViteSourceMapHooks(sentryBuildPluginManager, sourceMapHandling) : void 0;
	return {
		main: {
			name,
			buildStart,
			...flagReplacement.hooks,
			...viteSourceMapHooks ? {
				configResolved: viteSourceMapHooks.configResolved,
				outputOptions: viteSourceMapHooks.outputOptions
			} : { outputOptions: sourceMapHandling.outputOptions },
			...releaseHtmlInjection ? { transformIndexHtml: releaseHtmlInjection.transformIndexHtml } : {},
			renderChunk,
			generateBundle: {
				order: "pre",
				handler: generateBundle
			},
			writeBundle
		},
		transform: transformPlugin,
		post: {
			name: buildTool === "vite" ? "sentry-vite-upload-staging" : "sentry-rollup-upload-staging",
			...viteSourceMapHooks ? { config: viteSourceMapHooks.config } : {},
			generateBundle: {
				order: "post",
				async handler(outputOptions, bundle, isWrite) {
					if (buildTool === "vite" && stampEmittedFiles) stampDebugIds(bundle, false);
					await sourceMapHandling.stageSourceMaps(outputOptions, bundle, isWrite);
				}
			}
		},
		moduleVersions: mayInjectModuleVersions(options.injectModuleVersions, buildTool) ? createModuleVersionsPlugin(sentryBuildPluginManager, buildTool, options.injectModuleVersions === true) : void 0
	};
}
/**
* Replaces the module versions placeholder in its own plugin, so builds that cannot contain it register no
* `transform` hook, and the hook filter keeps every other module from reaching the handler.
*/
function createModuleVersionsPlugin(sentryBuildPluginManager, buildTool, forced) {
	let root;
	let viteSsrBuild = false;
	return {
		name: `sentry-${buildTool}-module-versions`,
		...buildTool === "vite" ? {
			configResolved(config) {
				root = config.root;
				viteSsrBuild = !!config.build.ssr;
			},
			...forced ? {} : { applyToEnvironment: isServerEnvironment }
		} : {},
		transform: {
			filter: {
				id: JS_MODULE_ID_FILTER,
				code: SERVER_MODULES_PLACEHOLDER
			},
			handler(code) {
				if (!code.includes("__SENTRY_SERVER_MODULES__")) return null;
				const environment = this?.environment;
				const serverModules = sentryBuildPluginManager.getModuleVersions({
					root,
					isServerBuild: environment ? isServerEnvironment(environment) : viteSsrBuild
				});
				return serverModules ? replaceInCode(code, getServerModulesReplacement(serverModules)) : null;
			}
		}
	};
}
function isServerEnvironment(environment) {
	return environment.config?.consumer === "server";
}
/**
* @ignore - this is the internal plugin factory function only used for the Vite plugin!
*/
function _rollupPluginInternal(userOptions = {}, buildTool, buildToolMajorVersion) {
	return _createRollupPluginInternals(userOptions, buildTool, buildToolMajorVersion).main;
}
function sentryRollupPlugin(userOptions = {}) {
	const { main, transform, post, moduleVersions } = _createRollupPluginInternals(userOptions, "rollup");
	return [
		main,
		transform,
		moduleVersions,
		post
	].filter((plugin) => plugin !== void 0);
}
export { _createRollupPluginInternals, _rollupPluginInternal, sentryRollupPlugin };

//# sourceMappingURL=index.js.map