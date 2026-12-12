export declare const googleGenAiConfig: ({
    channelName: string;
    module: {
        name: string;
        versionRange: string;
        filePath: string;
    };
    functionQuery: {
        expressionName: "generateContent" | "generateContentStream";
        kind: 'Auto';
    };
} | {
    channelName: string;
    module: {
        name: string;
        versionRange: string;
        filePath: string;
    };
    functionQuery: {
        className: string;
        methodName: string;
        kind: 'Auto';
    };
} | {
    channelName: string;
    module: {
        name: string;
        versionRange: string;
        filePath: string;
    };
    functionQuery: {
        className: string;
        methodName: string;
        kind: 'Async';
    };
} | {
    channelName: string;
    module: {
        name: string;
        versionRange: string;
        filePath: string;
    };
    functionQuery: {
        className: string;
        methodName: string;
        kind: 'Sync';
    };
})[];
export declare const googleGenAiModuleNames: string[];
export declare const googleGenAiChannels: {
    readonly GOOGLE_GENAI_GENERATE_CONTENT: 'orchestrion:@google/genai:generate-content';
    readonly GOOGLE_GENAI_EMBED_CONTENT: 'orchestrion:@google/genai:embed-content';
    readonly GOOGLE_GENAI_CHAT: 'orchestrion:@google/genai:chat';
    readonly GOOGLE_GENAI_DECIDE: 'orchestrion:@google/genai:decide';
    readonly GOOGLE_GENAI_INTERACTIONS: 'orchestrion:@google/genai:interactions';
};
//# sourceMappingURL=google-genai.d.ts.map