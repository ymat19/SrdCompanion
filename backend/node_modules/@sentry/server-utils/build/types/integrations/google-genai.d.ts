import type { GoogleGenAIOptions } from '../ai/google-genai/types';
/**
 * Diagnostics-channel-based Google GenAI integration. Subscribes to the
 * `orchestrion:@google/genai:*` diagnostics_channels injected into the SDK's `Models`
 * (`generateContent`/`generateContentStream`/`embedContent`), `Chat`
 * (`sendMessage`/`sendMessageStream`), decisions (`create`) and interactions (`create`) methods, so it requires the Sentry
 * runtime hook or bundler plugin.
 */
export declare const googleGenAIIntegration: (options?: GoogleGenAIOptions | undefined) => import("@sentry/core").Integration & {
    name: "Google_GenAI";
};
//# sourceMappingURL=google-genai.d.ts.map