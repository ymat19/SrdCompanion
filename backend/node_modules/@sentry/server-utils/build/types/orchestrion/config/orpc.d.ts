export declare const orpcConfig: ({
    channelName: string;
    module: {
        name: string;
        versionRange: string;
        filePath: string;
    };
    functionQuery: {
        functionName: string;
        kind: "Async";
        className?: undefined;
        methodName?: undefined;
    };
} | {
    channelName: string;
    module: {
        name: string;
        versionRange: string;
        filePath: string;
    };
    functionQuery: {
        functionName?: undefined;
        className: string;
        methodName: string;
        kind: "Sync";
    };
})[];
export declare const orpcModuleNames: string[];
export declare const orpcChannels: {
    readonly ORPC_EXECUTE_PROCEDURE: 'orchestrion:@orpc/server:executeProcedure';
    readonly ORPC_ENCODE_OUTPUT: 'orchestrion:@orpc/server:encodeOutput';
    readonly ORPC_ENCODE_ERROR: 'orchestrion:@orpc/server:encodeError';
};
//# sourceMappingURL=orpc.d.ts.map