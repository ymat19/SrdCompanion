let _sentry_core = require("@sentry/core");
// src/core/sourcemap-settings.ts
const NO_CHANGE = {
	enableHidden: false,
	deleteAfterUpload: false
};
const SOURCE_MAPS_OFF_MESSAGE = "Source map generation is turned off in your bundler, so Sentry cannot un-minify your stack traces. Remove the setting to let the plugin generate hidden source maps, upload them to Sentry and remove them from the build output.";
const INLINE_SOURCE_MAPS_MESSAGE = "Source maps are inlined into your bundles. They are uploaded to Sentry, but inline source maps ship your source code to users and cannot be removed after the upload. Remove the setting to let the plugin generate hidden source maps instead.";
/**
* Reads `sourcemaps.upload` and `sourcemaps.injectDebugIds`. When neither is set,
* `sourcemaps.disable` decides.
*/
function getSourceMapFeatures(options) {
	const { injectDebugIds, upload } = (0, _sentry_core.resolveSourceMapsFeatures)(options.sourcemaps);
	return {
		injectDebugIds,
		upload,
		stampEmittedFiles: injectDebugIds && !upload
	};
}
/** Reads the internal `sourcemaps.sdkDeleteSourceMaps` option, calling its function form if given. */
function getSdkDeleteSourceMaps(options, environment) {
	const value = options.sourcemaps?.sdkDeleteSourceMaps;
	return typeof value === "function" ? value(environment) : value;
}
/**
* Reads `sourcemaps.delete`. When it is unset, `sourcemaps.deleteSourcemapsAfterUpload` decides, and
* then the SDK.
*/
function getDeleteOption(options, environment) {
	return options.sourcemaps?.delete ?? options.sourcemaps?.deleteSourcemapsAfterUpload ?? getSdkDeleteSourceMaps(options, environment);
}
/**
* Decides whether the plugin turns hidden source maps on and whether it removes the maps from the
* build output after the upload. The plugin only turns maps on when an upload can run, and only
* removes maps it turned on itself unless `deleteSourcemapsAfterUpload` or the SDK's
* `sdkDeleteSourceMaps` says otherwise. The user's `deleteSourcemapsAfterUpload` wins over the SDK.
*/
function decideSourceMapHandling(kind, options, uploadPossible, environment) {
	const features = getSourceMapFeatures(options);
	if (options.sourcemaps?.delete !== void 0) return decideWithDeleteOption(kind, options.sourcemaps.delete, features, uploadPossible);
	const userDeleteOption = options.sourcemaps?.deleteSourcemapsAfterUpload;
	const sdkDeleteOption = getSdkDeleteSourceMaps(options, environment);
	const deleteOption = userDeleteOption ?? sdkDeleteOption;
	const sdkRemovesAll = sdkDeleteOption === true;
	const fromUser = userDeleteOption !== void 0;
	if (!uploadPossible || !features.upload) {
		if (deleteOption !== true || kind !== "hidden" && kind !== "visible") return NO_CHANGE;
		if (!features.upload && !sdkRemovesAll) return {
			...NO_CHANGE,
			log: {
				level: "warn",
				message: `\`sourcemaps.deleteSourcemapsAfterUpload\` is set, but source map upload is disabled with ${(0, _sentry_core.resolveSourceMapsFeatures)(options.sourcemaps).legacyDisable ? "`sourcemaps.disable`" : "`sourcemaps.upload` or `sourcemaps.injectDebugIds`"}, so the source maps are not removed.`
			}
		};
		return {
			enableHidden: kind === "visible",
			deleteAfterUpload: true,
			removeAllSourceMaps: sdkRemovesAll,
			log: fromUser ? {
				level: "warn",
				message: "Source maps are not uploaded, but they are removed from the build output because `sourcemaps.deleteSourcemapsAfterUpload` is set."
			} : {
				level: "info",
				message: "Source maps are not uploaded, but the Sentry SDK removes them from the build output."
			}
		};
	}
	switch (kind) {
		case "off": return {
			...NO_CHANGE,
			log: {
				level: "warn",
				message: SOURCE_MAPS_OFF_MESSAGE
			}
		};
		case "inline": return {
			...NO_CHANGE,
			log: {
				level: "warn",
				message: INLINE_SOURCE_MAPS_MESSAGE
			}
		};
		case "unset":
			if (deleteOption === false) return {
				enableHidden: true,
				deleteAfterUpload: false,
				log: {
					level: "info",
					message: "Enabling hidden source maps. They are uploaded to Sentry and kept in the build output."
				}
			};
			return {
				enableHidden: true,
				deleteAfterUpload: true,
				removeAllSourceMaps: true,
				log: {
					level: "info",
					message: "Enabling hidden source maps. They are uploaded to Sentry and removed from the build output. Set `sourcemaps.delete: false` to keep them."
				}
			};
		case "hidden":
			if (deleteOption !== true) return NO_CHANGE;
			return {
				enableHidden: false,
				deleteAfterUpload: true,
				removeAllSourceMaps: sdkRemovesAll
			};
		case "visible":
			if (deleteOption !== true) return NO_CHANGE;
			return {
				enableHidden: true,
				deleteAfterUpload: true,
				removeAllSourceMaps: sdkRemovesAll,
				log: {
					level: "info",
					message: fromUser ? "Switching to hidden source maps because `sourcemaps.deleteSourcemapsAfterUpload` is set. Without the `sourceMappingURL` comment browsers do not request the removed map files." : "Switching to hidden source maps, because the Sentry SDK removes them from the build output. Without the `sourceMappingURL` comment browsers do not request the removed map files."
				}
			};
	}
}
/**
* The decision when `sourcemaps.delete` is set. Unlike `deleteSourcemapsAfterUpload`, it does not
* depend on an upload: `true` removes every source map of the build, and `false` keeps the hidden
* source maps the plugin turns on, also when nothing is uploaded.
*/
function decideWithDeleteOption(kind, deleteSourceMaps, features, uploadPossible) {
	switch (kind) {
		case "off": return uploadPossible ? {
			...NO_CHANGE,
			log: {
				level: "warn",
				message: SOURCE_MAPS_OFF_MESSAGE
			}
		} : NO_CHANGE;
		case "inline": return uploadPossible ? {
			...NO_CHANGE,
			log: {
				level: "warn",
				message: INLINE_SOURCE_MAPS_MESSAGE
			}
		} : NO_CHANGE;
		case "unset":
			if (deleteSourceMaps) return uploadPossible ? {
				enableHidden: true,
				deleteAfterUpload: true,
				removeAllSourceMaps: true,
				log: {
					level: "info",
					message: "Enabling hidden source maps. They are uploaded to Sentry and removed from the build output."
				}
			} : NO_CHANGE;
			if (!features.injectDebugIds) return NO_CHANGE;
			return {
				enableHidden: true,
				deleteAfterUpload: false,
				log: {
					level: "info",
					message: uploadPossible ? "Enabling hidden source maps. They are uploaded to Sentry and kept in the build output." : "Enabling hidden source maps. They are not uploaded to Sentry and are kept in the build output, because `sourcemaps.delete` is `false`."
				}
			};
		case "hidden":
		case "visible":
			if (!deleteSourceMaps) return NO_CHANGE;
			return {
				enableHidden: kind === "visible",
				deleteAfterUpload: true,
				removeAllSourceMaps: true,
				log: uploadPossible ? kind === "visible" ? {
					level: "info",
					message: "Switching to hidden source maps because `sourcemaps.delete` is set. Without the `sourceMappingURL` comment browsers do not request the removed map files."
				} : void 0 : {
					level: "warn",
					message: "Source maps are not uploaded, but they are removed from the build output because `sourcemaps.delete` is set."
				}
			};
	}
}
exports.decideSourceMapHandling = decideSourceMapHandling;
exports.getDeleteOption = getDeleteOption;
exports.getSdkDeleteSourceMaps = getSdkDeleteSourceMaps;
exports.getSourceMapFeatures = getSourceMapFeatures;

//# sourceMappingURL=sourcemap-settings.js.map