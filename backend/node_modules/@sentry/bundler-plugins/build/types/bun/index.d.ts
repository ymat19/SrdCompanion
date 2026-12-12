import type { Options } from '../core';
interface BunBuildArtifact {
    path: string;
    kind: string;
}
type BunSourceMapSetting = 'none' | 'linked' | 'inline' | 'external' | boolean;
interface BunBuildConfig {
    banner?: string;
    sourcemap?: BunSourceMapSetting;
    outdir?: string;
    define?: Record<string, string>;
    target?: 'browser' | 'bun' | 'node';
    format?: 'esm' | 'cjs' | 'iife';
}
interface BunPluginBuilder {
    config?: BunBuildConfig;
    onEnd: (callback: (result: {
        outputs: BunBuildArtifact[];
    }) => void | Promise<void>) => void;
}
interface BunPlugin {
    name: string;
    setup: (build: BunPluginBuilder) => void;
}
export declare function sentryBunPlugin(userOptions?: Options): BunPlugin;
export default sentryBunPlugin;
export type { Options as SentryBunPluginOptions } from '../core';
//# sourceMappingURL=index.d.ts.map