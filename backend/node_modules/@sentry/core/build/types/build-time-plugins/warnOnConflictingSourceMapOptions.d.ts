/** The source map options that can conflict with each other or are deprecated. */
export interface ConflictingSourceMapOptions {
    disable?: boolean | 'disable-upload';
    upload?: boolean;
    injectDebugIds?: boolean;
    delete?: boolean;
    deleteSourcemapsAfterUpload?: unknown;
    filesToDeleteAfterUpload?: unknown;
}
/**
 * Warns about deprecated `sourcemaps` options and about options that conflict with each other. It
 * logs each warning once per process.
 *
 * The bundler plugin calls this for the options it gets. SDKs that apply some of the options
 * themselves call it with the user's options, because the plugin does not see them all.
 *
 * @param sourcemaps The user's `sourcemaps` options, if any.
 * @param logWarning Called with each warning message. Defaults to `console.warn` with a
 * `[Sentry]` prefix. Pass a logger that adds its own prefix to route the warnings through it.
 *
 * @internal Only meant for Sentry-internal SDK usage.
 * @hidden
 */
export declare function warnOnConflictingSourceMapOptions(sourcemaps: ConflictingSourceMapOptions | undefined, logWarning?: (message: string) => void): void;
//# sourceMappingURL=warnOnConflictingSourceMapOptions.d.ts.map