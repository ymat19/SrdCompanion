const require_ast = require("./ast.js");
const require_parse = require("./parse.js");
// src/rewriter/module-shape.ts
/** Binding name used for a module's default export. */
const DEFAULT_EXPORT = "default";
function emptyShape() {
	return {
		classes: /* @__PURE__ */ new Map(),
		imports: /* @__PURE__ */ new Map(),
		namespaces: /* @__PURE__ */ new Map(),
		reexports: /* @__PURE__ */ new Map(),
		localExports: /* @__PURE__ */ new Map(),
		starExports: []
	};
}
/** Collect the shape of a module from its parsed AST. */
function shapeFromAst(ast) {
	const shape = emptyShape();
	for (const node of ast.body) switch (node.type) {
		case "ClassDeclaration":
			addAstClass(shape, node);
			break;
		case "ImportDeclaration":
			addAstImports(shape, node);
			break;
		case "ExportNamedDeclaration":
			addAstNamedExport(shape, node);
			break;
		case "ExportDefaultDeclaration": {
			const decl = node.declaration;
			if (decl.type === "ClassDeclaration" || decl.type === "ClassExpression") {
				shape.defaultExportIsClass = true;
				shape.defaultExportSuper = superRefFromNode(decl.superClass);
				addAstClass(shape, decl);
			} else if (decl.type === "Identifier") shape.defaultExportName = decl.name;
			break;
		}
		case "ExportAllDeclaration": {
			const starNode = node;
			const source = starNode.exported || require_ast.isTypeOnlyExport(starNode) ? void 0 : asString(starNode.source?.value);
			if (source) shape.starExports.push(source);
			break;
		}
	}
	return shape;
}
/**
* Extract the module shape from unprocessed source, such as a sibling module
* read off disk. Returns `undefined` when the source does not parse.
*/
function shapeFromSource(code, id) {
	const lang = require_parse.langFromId(id);
	for (const candidate of lang === "tsx" ? [lang] : [lang, "tsx"]) try {
		return shapeFromAst(require_parse.parseModule(code, id, candidate));
	} catch {}
}
function superRefFromNode(node) {
	const superClass = require_ast.superClassTarget(node);
	if (!superClass) return void 0;
	if (superClass.type === "Identifier") return {
		kind: "identifier",
		name: superClass.name
	};
	if (superClass.type === "MemberExpression") {
		const member = superClass;
		const object = member.object?.type === "Identifier" ? member.object.name : void 0;
		const property = member.property?.name;
		if (object && property) return {
			kind: "member",
			object,
			property
		};
	}
}
function addAstClass(shape, classNode) {
	if (classNode.id?.name) shape.classes.set(classNode.id.name, superRefFromNode(classNode.superClass));
}
function addAstImports(shape, node) {
	const source = asString(node.source?.value);
	if (!source || node.importKind === "type") return;
	for (const specifier of node.specifiers ?? []) {
		const local = specifier.local?.name;
		if (!local || specifier.importKind === "type") continue;
		const imported = require_ast.exportedName(specifier.imported);
		if (specifier.type === "ImportSpecifier" && imported) shape.imports.set(local, {
			source,
			imported
		});
		else if (specifier.type === "ImportDefaultSpecifier") shape.imports.set(local, {
			source,
			imported: DEFAULT_EXPORT
		});
		else if (specifier.type === "ImportNamespaceSpecifier") shape.namespaces.set(local, source);
	}
}
function addAstNamedExport(shape, node) {
	if (node.declaration?.type === "ClassDeclaration") {
		addAstClass(shape, node.declaration);
		return;
	}
	if (require_ast.isTypeOnlyExport(node)) return;
	const source = asString(node.source?.value);
	for (const specifier of node.specifiers ?? []) {
		const exported = require_ast.exportedName(specifier.exported);
		const local = require_ast.exportedName(specifier.local);
		if (!exported || !local || require_ast.isTypeOnlyExport(specifier)) continue;
		if (source) shape.reexports.set(exported, {
			source,
			imported: local
		});
		else shape.localExports.set(exported, local);
	}
}
function asString(value) {
	return typeof value === "string" && value ? value : void 0;
}
exports.DEFAULT_EXPORT = DEFAULT_EXPORT;
exports.shapeFromAst = shapeFromAst;
exports.shapeFromSource = shapeFromSource;

//# sourceMappingURL=module-shape.js.map