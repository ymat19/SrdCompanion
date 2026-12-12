import type { NitroTaskRegistry } from './nitroTypes';
/**
 * Wraps the `run` function of every registered Nitro task to capture errors it throws.
 *
 * Nitro's scheduler catches task errors and only logs them, so they never reach the `error` hook.
 * A run outside a span, such as a scheduled run, gets its own isolation scope and trace, so its errors and scope data
 * are not shared with other runs or with anything else outside a request.
 */
export declare function instrumentNitroTasks(tasks: NitroTaskRegistry): void;
//# sourceMappingURL=instrumentTasks.d.ts.map