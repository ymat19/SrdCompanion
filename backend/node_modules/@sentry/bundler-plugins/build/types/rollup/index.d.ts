import type { ChunkGraphNode, InternalOptions, Options } from '../core';
import type { SourceMap } from 'magic-string';
import MagicString from 'magic-string';
import { type OutputBundle } from './debug-id-stamping';
import { type OutputDestinationOptions } from './source-map-handling';
import { type ViteResolvedConfig } from '../vite/source-map-hooks';
import { type BuildInputOptions, type ViteHookContext } from '../vite/release-html-injection';
type TransformResult = {
    code: string;
    map?: SourceMap | string | {
        mappings: string;
    } | null;
} | null | undefined;
type PluginContext = ViteHookContext & {
    meta?: {
        rolldownVersion?: string;
    };
};
/**
 * @ignore - internal plugin factory shared by the Rollup and Vite plugins.
 *
 * `main` carries injection, release creation and the upload. `transform` changes modules, and is
 * only there when an option needs it. `post` runs last in `generateBundle`,
 * copies chunks and their source maps into the upload staging folder and drops the map assets
 * from the bundle, so the bundler never writes them.
 */
export declare function _createRollupPluginInternals(userOptions: InternalOptions | undefined, buildTool: 'rollup' | 'vite', buildToolMajorVersion?: string): {
    main: {
        name: string;
    };
    transform: undefined;
    post: undefined;
    moduleVersions?: undefined;
} | {
    main: {
        config?: () => {
            define: {
                [x: string]: boolean | undefined;
            };
        };
        name: string;
        buildStart: (this: ViteHookContext | undefined, inputOptions?: BuildInputOptions) => void;
        configResolved: (config: ViteResolvedConfig) => void;
        outputOptions: (rawOutputOptions: import("./source-map-handling").OutputOptions) => import("./source-map-handling").OutputOptions | null;
        transformIndexHtml?: ((html: string, ctx: {
            server?: unknown;
        }) => {
            tag: string;
            children: string;
            injectTo: 'head';
        }[] | undefined) | undefined;
        renderChunk: (this: PluginContext | undefined, code: string, chunk: {
            fileName: string;
            facadeModuleId?: string | null;
            isEntry?: boolean;
        }, _?: unknown, meta?: {
            magicString?: MagicString;
            chunks?: Record<string, ChunkGraphNode>;
        }) => {
            code: string;
            map?: SourceMap;
        } | null;
        generateBundle: {
            order: 'pre';
            handler: (this: PluginContext | undefined, _outputOptions: unknown, bundle: OutputBundle) => void;
        };
        writeBundle: (outputOptions: OutputDestinationOptions, bundle: OutputBundle | undefined) => Promise<void>;
    } | {
        config?: () => {
            define: {
                [x: string]: boolean | undefined;
            };
        };
        name: string;
        buildStart: (this: ViteHookContext | undefined, inputOptions?: BuildInputOptions) => void;
        outputOptions: (rawOutputOptions: import("./source-map-handling").OutputOptions) => import("./source-map-handling").OutputOptions | null;
        transformIndexHtml?: ((html: string, ctx: {
            server?: unknown;
        }) => {
            tag: string;
            children: string;
            injectTo: 'head';
        }[] | undefined) | undefined;
        renderChunk: (this: PluginContext | undefined, code: string, chunk: {
            fileName: string;
            facadeModuleId?: string | null;
            isEntry?: boolean;
        }, _?: unknown, meta?: {
            magicString?: MagicString;
            chunks?: Record<string, ChunkGraphNode>;
        }) => {
            code: string;
            map?: SourceMap;
        } | null;
        generateBundle: {
            order: 'pre';
            handler: (this: PluginContext | undefined, _outputOptions: unknown, bundle: OutputBundle) => void;
        };
        writeBundle: (outputOptions: OutputDestinationOptions, bundle: OutputBundle | undefined) => Promise<void>;
    };
    transform: import("../rewriter").TransformPlugin | undefined;
    post: {
        name: string;
        config?: ((userConfig: import("../vite/source-map-hooks").ViteUserConfig, env: {
            command: string;
        }) => import("../vite/source-map-hooks").ViteUserConfig | null) | undefined;
        generateBundle: {
            order: 'post';
            handler(outputOptions: OutputDestinationOptions, bundle: OutputBundle, isWrite?: boolean): Promise<void>;
        };
    };
    moduleVersions: {
        name: string;
        configResolved?: ((config: ViteResolvedConfig) => void) | undefined;
        applyToEnvironment?: typeof isServerEnvironment | undefined;
        transform: {
            filter: {
                id: RegExp;
                code: string;
            };
            handler(this: ViteHookContext | undefined, code: string): TransformResult;
        };
    } | undefined;
};
type ViteEnvironment = NonNullable<ViteHookContext['environment']>;
declare function isServerEnvironment(environment: ViteEnvironment): boolean;
/**
 * @ignore - this is the internal plugin factory function only used for the Vite plugin!
 */
export declare function _rollupPluginInternal(userOptions: Options | undefined, buildTool: 'rollup' | 'vite', buildToolMajorVersion?: string): {
    name: string;
} | {
    config?: () => {
        define: {
            [x: string]: boolean | undefined;
        };
    };
    name: string;
    buildStart: (this: ViteHookContext | undefined, inputOptions?: BuildInputOptions) => void;
    configResolved: (config: ViteResolvedConfig) => void;
    outputOptions: (rawOutputOptions: import("./source-map-handling").OutputOptions) => import("./source-map-handling").OutputOptions | null;
    transformIndexHtml?: ((html: string, ctx: {
        server?: unknown;
    }) => {
        tag: string;
        children: string;
        injectTo: 'head';
    }[] | undefined) | undefined;
    renderChunk: (this: PluginContext | undefined, code: string, chunk: {
        fileName: string;
        facadeModuleId?: string | null;
        isEntry?: boolean;
    }, _?: unknown, meta?: {
        magicString?: MagicString;
        chunks?: Record<string, ChunkGraphNode>;
    }) => {
        code: string;
        map?: SourceMap;
    } | null;
    generateBundle: {
        order: 'pre';
        handler: (this: PluginContext | undefined, _outputOptions: unknown, bundle: OutputBundle) => void;
    };
    writeBundle: (outputOptions: OutputDestinationOptions, bundle: OutputBundle | undefined) => Promise<void>;
} | {
    config?: () => {
        define: {
            [x: string]: boolean | undefined;
        };
    };
    name: string;
    buildStart: (this: ViteHookContext | undefined, inputOptions?: BuildInputOptions) => void;
    outputOptions: (rawOutputOptions: import("./source-map-handling").OutputOptions) => import("./source-map-handling").OutputOptions | null;
    transformIndexHtml?: ((html: string, ctx: {
        server?: unknown;
    }) => {
        tag: string;
        children: string;
        injectTo: 'head';
    }[] | undefined) | undefined;
    renderChunk: (this: PluginContext | undefined, code: string, chunk: {
        fileName: string;
        facadeModuleId?: string | null;
        isEntry?: boolean;
    }, _?: unknown, meta?: {
        magicString?: MagicString;
        chunks?: Record<string, ChunkGraphNode>;
    }) => {
        code: string;
        map?: SourceMap;
    } | null;
    generateBundle: {
        order: 'pre';
        handler: (this: PluginContext | undefined, _outputOptions: unknown, bundle: OutputBundle) => void;
    };
    writeBundle: (outputOptions: OutputDestinationOptions, bundle: OutputBundle | undefined) => Promise<void>;
};
export declare function sentryRollupPlugin(userOptions?: Options): any;
export type { Options as SentryRollupPluginOptions } from '../core';
//# sourceMappingURL=index.d.ts.map