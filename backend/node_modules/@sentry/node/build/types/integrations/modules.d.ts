/**
 * Adds the app's packages to the event. Versions injected at build time (e.g. by the Next.js SDK) are used as is.
 * Otherwise, it uses exact installed versions where they resolve from the entry file, and declared ranges for the rest.
 */
export declare const modulesIntegration: () => import("@sentry/core").Integration & {
    name: "Modules";
};
//# sourceMappingURL=modules.d.ts.map