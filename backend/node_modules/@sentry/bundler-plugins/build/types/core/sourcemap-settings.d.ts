import type { NormalizedOptions } from './options-mapping';
/**
 * The user's source map setting in the bundler, reduced to what matters for upload and deletion.
 *
 * - `unset`: the user did not configure source maps
 * - `off`: source map generation is turned off
 * - `visible`: separate map files with a `sourceMappingURL` comment
 * - `hidden`: separate map files without the comment
 * - `inline`: the map is embedded into the bundle
 */
export type SourceMapKind = 'unset' | 'off' | 'visible' | 'hidden' | 'inline';
export type SourceMapDecision = {
    /** Switch the bundler to hidden source maps. */
    enableHidden: boolean;
    /** Remove the source maps from the build output once they are uploaded. */
    deleteAfterUpload: boolean;
    /**
     * With `deleteAfterUpload`, remove every source map of the build, also those of CSS and of chunks
     * the upload leaves out. Set when the plugin or the SDK turned the source maps on.
     */
    removeAllSourceMaps?: boolean;
    log?: {
        level: 'info' | 'warn';
        message: string;
    };
};
export type SourceMapFeatures = {
    /** The plugin adds debug IDs to the bundles and their source maps. */
    injectDebugIds: boolean;
    /** The plugin uploads the source maps. Never `true` without `injectDebugIds`. */
    upload: boolean;
    /**
     * The plugin writes the debug IDs into the emitted files and source maps. The upload only stamps
     * temp copies, so without an upload the emitted files get them and a later manual upload needs
     * no inject step.
     */
    stampEmittedFiles: boolean;
};
/**
 * Reads `sourcemaps.upload` and `sourcemaps.injectDebugIds`. When neither is set,
 * `sourcemaps.disable` decides.
 */
export declare function getSourceMapFeatures(options: NormalizedOptions): SourceMapFeatures;
/** Reads the internal `sourcemaps.sdkDeleteSourceMaps` option, calling its function form if given. */
export declare function getSdkDeleteSourceMaps(options: NormalizedOptions, environment?: string): boolean | undefined;
/**
 * Reads `sourcemaps.delete`. When it is unset, `sourcemaps.deleteSourcemapsAfterUpload` decides, and
 * then the SDK.
 */
export declare function getDeleteOption(options: NormalizedOptions, environment?: string): boolean | undefined;
/**
 * Decides whether the plugin turns hidden source maps on and whether it removes the maps from the
 * build output after the upload. The plugin only turns maps on when an upload can run, and only
 * removes maps it turned on itself unless `deleteSourcemapsAfterUpload` or the SDK's
 * `sdkDeleteSourceMaps` says otherwise. The user's `deleteSourcemapsAfterUpload` wins over the SDK.
 */
export declare function decideSourceMapHandling(kind: SourceMapKind, options: NormalizedOptions, uploadPossible: boolean, environment?: string): SourceMapDecision;
//# sourceMappingURL=sourcemap-settings.d.ts.map