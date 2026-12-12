export interface TrustedScriptURL {
    toString(): string;
}
export interface ScriptURLPolicy {
    createScriptURL(input: string): TrustedScriptURL;
}
//# sourceMappingURL=trustedTypes.d.ts.map