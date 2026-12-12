import type { Client } from '../../client';
/**
 * Emits `afterWrapMcpServer` for a freshly wrapped server, or holds up to 100 servers until a client inits.
 */
export declare function notifyMcpServerWrapped(server: object): void;
/**
 * Emits `afterWrapMcpServer` on the client for every server wrapped before it existed.
 * Runs after the client set up its integrations, so they receive the servers.
 */
export declare function emitMcpServersWrappedBeforeInit(client: Client): void;
//# sourceMappingURL=wrappedServers.d.ts.map