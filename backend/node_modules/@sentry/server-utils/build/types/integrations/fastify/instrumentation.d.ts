import type { FastifyInstance, FastifyInstrumentationOptions } from './types';
/**
 * Wire up the request/hook/handler spans and error handling on a Fastify instance.
 *
 * This runs synchronously from the `fastify.initialization` diagnostics channel, which fires while
 * `Fastify()` is still constructing the instance, before any user code runs. Doing it synchronously
 * (rather than via `instance.register()`, which defers the work until the boot phase) is what lets us
 * patch `addHook`/`setNotFoundHandler` in time: `addHook` runs immediately, so hooks a user adds
 * synchronously before `listen()`/`ready()` would otherwise slip through un-instrumented.
 */
export declare function instrumentFastifyInstance(instance: FastifyInstance, options?: FastifyInstrumentationOptions): void;
/**
 * Set up the Fastify (>= 3.21.0 < 7) instrumentation by subscribing to the `fastify.initialization`
 * diagnostics channel and synchronously instrumenting every Fastify instance as it is created.
 * Only the options of the first call apply.
 */
export declare function instrumentFastify(options?: FastifyInstrumentationOptions): void;
//# sourceMappingURL=instrumentation.d.ts.map