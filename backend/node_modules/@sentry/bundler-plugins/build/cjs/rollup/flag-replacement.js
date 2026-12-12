// src/rollup/flag-replacement.ts
/**
* Vite replaces the flags itself, through `define`. Rollup has no
* `define`, so a rule replaces them.
*/
function createFlagReplacement(buildTool, replacementValues) {
	const hasFlags = Object.keys(replacementValues).length > 0;
	if (buildTool === "vite") return {
		hooks: hasFlags ? { config: () => ({ define: replacementValues }) } : {},
		rules: []
	};
	return {
		hooks: {},
		rules: hasFlags ? [flagReplacementRule(replacementValues)] : []
	};
}
function flagReplacementRule(replacementValues) {
	return {
		name: "bundle-size-flags",
		include: { code: /__(?:SENTRY|RRWEB)_/ },
		apply({ code, state }) {
			for (const [flag, value] of Object.entries(replacementValues)) for (let start = code.indexOf(flag); start !== -1; start = code.indexOf(flag, start + flag.length)) state.replace(start, start + flag.length, String(value));
		}
	};
}
exports.createFlagReplacement = createFlagReplacement;

//# sourceMappingURL=flag-replacement.js.map