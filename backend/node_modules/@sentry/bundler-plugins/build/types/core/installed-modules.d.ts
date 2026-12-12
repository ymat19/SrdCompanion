import type { Options } from './types';
/**
 * The dependencies of the app at `root`, with the exact version installed in `node_modules` where it resolves and
 * the declared range otherwise.
 */
export declare function getInstalledModules(root: string): Record<string, string>;
/**
 * Plugin options for frameworks that add the plugin although the user turned source maps off. For now they turn off
 * everything except injecting module versions: no source map upload, deletion or debug IDs, no release creation or
 * injection, and no telemetry.
 */
export declare function getDisabledSourcemapsOptions(options?: Pick<Options, 'debug' | 'injectModuleVersions' | '_metaOptions'>): Options;
//# sourceMappingURL=installed-modules.d.ts.map