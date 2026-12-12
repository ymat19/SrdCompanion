import type { VitePlugin } from '../orchestrion/bundler/vite';
import type { SentryNitroOptions } from './module';
export type SentryNitroVitePluginOptions = Pick<SentryNitroOptions, 'serverConfigFile'>;
/**
 * The Vite plugins that set up Sentry in a Nitro app (`nitro/vite`). They have no Vite hooks, only the `nitro` module
 * that `nitro/vite` installs, so every other Vite build ignores them.
 */
export declare function sentryNitroVitePlugins(options?: SentryNitroVitePluginOptions): VitePlugin[];
//# sourceMappingURL=vite.d.ts.map