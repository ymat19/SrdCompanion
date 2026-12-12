import { directivesEnd, exportedName } from "./ast.js";
// src/rewriter/imports.ts
/** Whether the module already binds `name` to the export of the same name from `module`. */
function hasImport(ast, module, name) {
	return ast.body.some((node) => {
		if (node.type !== "ImportDeclaration") return false;
		const importNode = node;
		if (importNode.source?.value !== module || importNode.importKind === "type") return false;
		return (importNode.specifiers ?? []).some((specifier) => specifier.type === "ImportSpecifier" && specifier.importKind !== "type" && exportedName(specifier.imported) === name && specifier.local?.name === name);
	});
}
/** Adds an import statement after the hashbang and directives, once per module. */
function addImport(state, ast, statement) {
	if (state.imports.has(statement)) return;
	state.imports.add(statement);
	const position = directivesEnd(ast);
	state.insert(position, position === 0 ? `${statement}\n` : `\n${statement}`);
}
export { addImport, hasImport };

//# sourceMappingURL=imports.js.map