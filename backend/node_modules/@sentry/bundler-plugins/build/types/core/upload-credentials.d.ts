export type UploadCredentials = {
    authToken?: string;
    org?: string;
    project?: string | string[];
};
/** The variables in `.env.sentry-build-plugin`, or `undefined` when the file does not exist. */
export declare function readSentryBuildPluginEnvFile(): Record<string, string> | undefined;
/** Reads `SENTRY_PROJECT`, which holds one project or a comma-separated list. */
export declare function parseProjectEnvVar(value: string | undefined): string | string[] | undefined;
/** The first credential the upload needs that is missing. */
export declare function getMissingUploadCredential({ authToken, org, project, }: UploadCredentials): 'no-auth-token' | 'no-org' | 'no-project' | undefined;
/**
 * Whether the plugin has the credentials to upload source maps. It reads the same environment
 * variables and `.env.sentry-build-plugin` file as the plugin, so SDKs can call it before they
 * create the plugin.
 */
export declare function hasSourceMapUploadCredentials(options: UploadCredentials | undefined): boolean;
//# sourceMappingURL=upload-credentials.d.ts.map