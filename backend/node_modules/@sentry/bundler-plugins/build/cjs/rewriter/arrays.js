// src/rewriter/arrays.ts
/**
* Replace an array literal of identifiers with `build(names)`, where `names`
* holds each identifier once, in source order. An empty array is left alone.
* An array holding anything other than plain identifiers is left alone and
* recorded as skipped under `label`.
*
* @returns whether the array was replaced
*/
function wrapArrayLiteral(state, arrayNode, label, build) {
	const elements = arrayNode.elements ?? [];
	if (elements.length === 0) return false;
	if (!elements.every((element) => element?.type === "Identifier")) {
		state.report.skipped.push(label);
		return false;
	}
	const names = [...new Set(elements.map((element) => element.name))];
	state.replace(arrayNode.start, arrayNode.end, build(names));
	state.needsImport = true;
	state.report.wrapped.push(label);
	return true;
}
exports.wrapArrayLiteral = wrapArrayLiteral;

//# sourceMappingURL=arrays.js.map