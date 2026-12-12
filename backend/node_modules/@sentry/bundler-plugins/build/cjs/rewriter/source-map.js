let _sentry_core = require("@sentry/core");
let magic_string = require("magic-string");
const require_ast = require("./ast.js");
// src/rewriter/source-map.ts
/**
* The map of a rewritten module. `namesFrom` is the module's AST. With it,
* the map gets the names of the identifiers it has segments for.
*/
function generateMap(ms, code, id, namesFrom) {
	const options = {
		source: (0, _sentry_core.stripUrlQueryAndFragment)(id),
		includeContent: true,
		hires: true
	};
	if (!namesFrom) return ms.generateMap(options);
	const map = ms.generateDecodedMap(options);
	const namesByOffset = identifierNamesByOffset(namesFrom);
	const lineOffsets = [0];
	for (let i = code.indexOf("\n"); i !== -1; i = code.indexOf("\n", i + 1)) lineOffsets.push(i + 1);
	const nameIndices = /* @__PURE__ */ new Map();
	for (const line of map.mappings) for (let i = 0; i < line.length; i++) {
		const segment = line[i];
		if (segment?.length !== 4) continue;
		const [generatedColumn, sourceIndex, sourceLine, sourceColumn] = segment;
		const name = namesByOffset.get((lineOffsets[sourceLine] ?? NaN) + sourceColumn);
		if (name === void 0) continue;
		let nameIndex = nameIndices.get(name);
		if (nameIndex === void 0) {
			nameIndex = map.names.push(name) - 1;
			nameIndices.set(name, nameIndex);
		}
		line[i] = [
			generatedColumn,
			sourceIndex,
			sourceLine,
			sourceColumn,
			nameIndex
		];
	}
	return new magic_string.SourceMap(map);
}
function identifierNamesByOffset(ast) {
	const names = /* @__PURE__ */ new Map();
	require_ast.walk(ast, (node) => {
		const { name } = node;
		if ((node.type === "Identifier" || node.type === "JSXIdentifier") && typeof name === "string" && typeof node.start === "number") names.set(node.start, name);
	});
	return names;
}
exports.generateMap = generateMap;

//# sourceMappingURL=source-map.js.map