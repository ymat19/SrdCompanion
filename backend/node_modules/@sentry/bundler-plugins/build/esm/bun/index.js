import "../_virtual/_rolldown/runtime.js";
import { CodeInjection, generateModuleMetadataInjectorCode, generateReleaseInjectorCode, getServerModulesDefinition } from "../core/utils.js";
import { createDebugIdUploadFunction } from "../core/debug-id-upload.js";
import { getSourceMapFeatures } from "../core/sourcemap-settings.js";
import { createSentryBuildPluginManager } from "../core/build-plugin-manager.js";
import { getDebugIdSnippet, isJsFile } from "../core/index.js";
import * as fs from "node:fs";
// src/bun/index.ts
const pluginName = "sentry-bun-plugin";
const DEBUG_ID_PLACEHOLDER = "sentry-bun-debug-id-placeholder-0000";
const BUN_DEBUG_ID_REGEX = /^\/\/# debugId=([0-9a-fA-F]{32})$(?![\s\S]*^\/\/# debugId=)/m;
function sourceMapKindFromBunSetting(setting) {
	switch (setting) {
		case void 0: return "unset";
		case false:
		case "none": return "off";
		case "external": return "hidden";
		case "inline": return "inline";
		default: return "visible";
	}
}
function bunDebugIdToUuid(bunDebugId) {
	const hex = bunDebugId.toLowerCase();
	return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}
function sentryBunPlugin(userOptions = {}) {
	const sentryBuildPluginManager = createSentryBuildPluginManager(userOptions, {
		loggerPrefix: userOptions._metaOptions?.loggerPrefixOverride ?? `[${pluginName}]`,
		buildTool: "bun",
		buildToolMajorVersion: process.versions["bun"]?.split(".")[0]
	});
	const { logger, normalizedOptions: options, bundleSizeOptimizationReplacementValues: replacementValues, bundleMetadata, createDependencyOnBuildArtifacts } = sentryBuildPluginManager;
	if (options.disable) return {
		name: "sentry-bun-noop-plugin",
		setup: () => void 0
	};
	const sourceMapFeatures = getSourceMapFeatures(options);
	const staticInjectionCode = new CodeInjection();
	if (options.release.inject === "html") logger.warn("`release.inject: 'html'` is not supported by the Bun plugin. Injecting the release into the startup chunks instead.");
	if (!options.release.inject) logger.debug("Release injection disabled via `release.inject` option. Will not inject release.");
	else if (!options.release.name) logger.debug("No release name provided. Will not inject release. Please set the `release.name` option to identify your release.");
	else staticInjectionCode.append(generateReleaseInjectorCode({
		release: options.release.name,
		injectBuildInformation: options._experiments.injectBuildInformation || false
	}));
	if (Object.keys(bundleMetadata).length > 0) staticInjectionCode.append(generateModuleMetadataInjectorCode(bundleMetadata));
	sentryBuildPluginManager.telemetry.emitBundlerPluginExecutionSignal().catch(() => {});
	async function replaceDebugIdPlaceholder(bundlePath) {
		const source = await fs.promises.readFile(bundlePath, "utf8");
		const bunDebugId = source.match(BUN_DEBUG_ID_REGEX)?.[1];
		if (!bunDebugId) {
			logger.debug(`Bun wrote no debug ID into the bundle. File will not be source mapped: ${bundlePath}`);
			return;
		}
		await fs.promises.writeFile(bundlePath, source.split(DEBUG_ID_PLACEHOLDER).join(bunDebugIdToUuid(bunDebugId)), "utf8");
	}
	return {
		name: pluginName,
		setup(build) {
			const config = build.config;
			if (!config) return;
			const sourceMapDecision = config.outdir ? sentryBuildPluginManager.sourceMaps.decide(sourceMapKindFromBunSetting(config.sourcemap)) : {
				enableHidden: false,
				deleteAfterUpload: false
			};
			if (sourceMapDecision.enableHidden) config.sourcemap = "external";
			const injectDebugIds = sourceMapFeatures.injectDebugIds && !!config.outdir && !!config.sourcemap && config.sourcemap !== "none";
			const injectionCode = new CodeInjection();
			injectionCode.append(staticInjectionCode);
			if (injectDebugIds) injectionCode.append(getDebugIdSnippet(DEBUG_ID_PLACEHOLDER));
			if (!injectionCode.isEmpty()) config.banner = config.banner ? `${config.banner}\n${injectionCode.code()}` : injectionCode.code();
			if (Object.keys(replacementValues).length > 0) {
				const replacementStringValues = {};
				Object.entries(replacementValues).forEach(([key, value]) => {
					replacementStringValues[key] = JSON.stringify(value);
				});
				config.define = {
					...config.define,
					...replacementStringValues
				};
			}
			const serverModules = sentryBuildPluginManager.getModuleVersions({ isServerBuild: config.target === "bun" || config.target === "node" || !config.target && config.format === "cjs" });
			if (serverModules) config.define = {
				...config.define,
				...getServerModulesDefinition(serverModules)
			};
			const freeGlobalDependencyOnBuildArtifacts = createDependencyOnBuildArtifacts();
			const upload = createDebugIdUploadFunction({ sentryBuildPluginManager });
			build.onEnd(async (result) => {
				const { sourceMaps } = sentryBuildPluginManager;
				const allMaps = result.outputs.filter((output) => output.kind === "sourcemap").map((output) => output.path);
				try {
					await sentryBuildPluginManager.createRelease();
					const deleteWithoutUpload = sourceMapDecision.deleteAfterUpload && !sourceMaps.uploadPossible;
					if (injectDebugIds) {
						const bundlePaths = result.outputs.filter((output) => output.kind === "entry-point" || output.kind === "chunk").map((output) => output.path);
						await Promise.all(bundlePaths.map(replaceDebugIdPlaceholder));
						if (sourceMapFeatures.upload) {
							const { uploaded, uploadedSourceMapPaths } = await upload(bundlePaths);
							if (sourceMapDecision.deleteAfterUpload && !deleteWithoutUpload) {
								const mapsToDelete = sourceMapDecision.removeAllSourceMaps ? allMaps : uploadedSourceMapPaths;
								if (uploaded || options.sourcemaps?.delete === true) await sourceMaps.deleteFromOutput(mapsToDelete);
								else if (mapsToDelete.length > 0) logger.error("The source maps were not uploaded, so they stay in the build output.");
							}
						}
					}
					if (deleteWithoutUpload) {
						const bundleOf = (map) => map.slice(0, -4);
						const isUploaded = (map) => isJsFile(bundleOf(map)) && sourceMaps.shouldUpload(bundleOf(map));
						await sourceMaps.deleteFromOutput(sourceMapDecision.removeAllSourceMaps ? allMaps : allMaps.filter(isUploaded));
					}
				} catch (error) {
					if (options.sourcemaps?.delete === true && sourceMapDecision.deleteAfterUpload) await sourceMaps.deleteFromOutput(allMaps);
					throw error;
				} finally {
					freeGlobalDependencyOnBuildArtifacts();
					await sentryBuildPluginManager.deleteArtifacts();
				}
			});
		}
	};
}
export { sentryBunPlugin as default, sentryBunPlugin };

//# sourceMappingURL=index.js.map