const require_ast = require("./ast.js");
// src/rewriter/class-extends.ts
/**
* Find top-level classes that (transitively, within this module) extend the
* given base class. A superclass must be a plain identifier (`extends Base`)
* or member access (`extends ns.Base`).
*
* Only same-file base chains are resolvable here; a base class imported from
* another module under a different name is invisible.
*/
function findClassesExtending(ast, base) {
	const bases = collectBaseImports(ast, base);
	if (bases.named.size === 0 && bases.namespaces.size === 0) return /* @__PURE__ */ new Set();
	const classes = /* @__PURE__ */ new Map();
	for (const node of ast.body) {
		const declaration = require_ast.declarationOf(node);
		if (declaration?.type !== "ClassDeclaration") continue;
		const classNode = declaration;
		if (classNode.id?.name) classes.set(classNode.id.name, classNode);
	}
	const found = /* @__PURE__ */ new Set();
	let changed = true;
	while (changed) {
		changed = false;
		for (const [name, classNode] of classes) {
			if (found.has(name)) continue;
			if (extendsBase(classNode.superClass, base, bases, found)) {
				found.add(name);
				changed = true;
			}
		}
	}
	return found;
}
function collectBaseImports(ast, base) {
	const named = /* @__PURE__ */ new Set();
	const namespaces = /* @__PURE__ */ new Set();
	for (const node of ast.body) {
		if (node.type !== "ImportDeclaration") continue;
		const importNode = node;
		if (importNode.source?.value !== base.module || importNode.importKind === "type") continue;
		for (const specifier of importNode.specifiers ?? []) {
			if (specifier.importKind === "type") continue;
			if (specifier.type === "ImportSpecifier" && specifier.imported?.name === base.name && specifier.local?.name) named.add(specifier.local.name);
			else if (specifier.type === "ImportNamespaceSpecifier" && specifier.local?.name) namespaces.add(specifier.local.name);
		}
	}
	return {
		named,
		namespaces
	};
}
function extendsBase(node, base, bases, detected) {
	const superClass = require_ast.superClassTarget(node);
	if (!superClass) return false;
	if (superClass.type === "Identifier") {
		const name = superClass.name;
		return bases.named.has(name) || detected.has(name);
	}
	if (superClass.type === "MemberExpression") {
		const member = superClass;
		return member.object?.type === "Identifier" && !!member.object.name && bases.namespaces.has(member.object.name) && member.property?.name === base.name;
	}
	return false;
}
exports.findClassesExtending = findClassesExtending;

//# sourceMappingURL=class-extends.js.map