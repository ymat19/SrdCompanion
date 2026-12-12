const require_ast = require("./ast.js");
// src/rewriter/exports.ts
/** Specifier name a `export { default as X } from '...'` re-export uses for the source's default. */
const DEFAULT_IMPORT = "default";
/** Top-level class declarations, exported or not, by name. */
function collectTopLevelClasses(ast) {
	const classes = /* @__PURE__ */ new Map();
	for (const node of ast.body) {
		const declaration = require_ast.declarationOf(node);
		if (declaration?.type !== "ClassDeclaration") continue;
		const classNode = declaration;
		if (classNode.id?.name) classes.set(classNode.id.name, classNode);
	}
	return classes;
}
/** Top-level value binding name → the statement that declares it. */
function collectDeclaringStatements(ast) {
	const statements = /* @__PURE__ */ new Map();
	for (const node of ast.body) {
		const declaration = require_ast.declarationOf(node);
		if (!declaration) continue;
		const names = declaration.type === "ImportDeclaration" ? valueImportNames(declaration) : require_ast.declaredNames(declaration) ?? [];
		for (const name of names) if (name) statements.set(name, node);
	}
	return statements;
}
function valueImportNames(node) {
	if (node.importKind === "type") return [];
	return (node.specifiers ?? []).filter((specifier) => specifier.importKind !== "type").map((specifier) => specifier.local?.name);
}
/**
* Top-level bindings already assigned the result of one of `wrapperNames`
* (`const X = wrap(...)`), so exporting one must not wrap it a second time.
*/
function collectManuallyWrappedLocals(ast, wrapperNames) {
	const locals = /* @__PURE__ */ new Set();
	for (const node of ast.body) {
		const declaration = require_ast.declarationOf(node);
		if (declaration?.type !== "VariableDeclaration") continue;
		for (const declarator of declaration.declarations ?? []) {
			const name = declarator.id?.type === "Identifier" ? declarator.id.name : void 0;
			const init = declarator.init;
			if (name && init && wrapperNames.some((wrapper) => require_ast.isCallToMethod(init, wrapper))) locals.add(name);
		}
	}
	return locals;
}
/** The value export statements (`export const`, `export { }`) that export `name`. */
function findNamedExports(ast, name) {
	const found = [];
	for (const node of ast.body) {
		if (node.type !== "ExportNamedDeclaration" || require_ast.isTypeOnlyExport(node)) continue;
		const exportNode = node;
		if (exportNode.declaration ? !!require_ast.declaredNames(exportNode.declaration)?.includes(name) : (exportNode.specifiers ?? []).some((specifier) => !require_ast.isTypeOnlyExport(specifier) && require_ast.exportedName(specifier.exported) === name)) found.push(exportNode);
	}
	return found;
}
/**
* Wrap a binding declared in this module and return the binding that holds the wrapper.
*
* The declaration is left exactly as written, so a class or function keeps its
* `Function.prototype.name`. Only the *export* has to become the wrapper, so the wrapper gets its
* own binding and the export is aliased to it.
*/
function wrapLocalBinding(state, localName, declaringNode, wrap) {
	const existing = state.wrappedLocals.get(localName);
	if (existing) return existing;
	const wrappedName = `__SENTRY_WRAPPED_${localName}__`;
	state.wrappedLocals.set(localName, wrappedName);
	state.insert(declaringNode.end, `\nconst ${wrappedName} = ${wrap(localName)};\n`);
	state.needsImport = true;
	return wrappedName;
}
/**
* Wrap `localName` where an inline export declares it (`export class X {}`,
* `export const x = ...`, `export function x() {}`). The `export` keyword is
* replaced by an export clause that aliases the name to the wrapper. Other
* names the same declaration exports are exported again, through their
* wrapper when a later call wraps them too.
*
* @returns whether the declaration exports `localName`
*/
function wrapInlineExport(state, exportNode, localName, wrap) {
	const declaration = exportNode.declaration;
	const names = declaration ? require_ast.declaredNames(declaration) : void 0;
	if (!declaration || !names?.includes(localName)) return false;
	wrapLocalBinding(state, localName, declaration, wrap);
	const specifiers = names.map((name) => {
		const wrappedName = state.wrappedLocals.get(name);
		return wrappedName ? `${wrappedName} as ${name}` : name;
	});
	const decoratorStart = declaration.decorators?.[0]?.start ?? exportNode.start;
	const start = Math.min(decoratorStart, exportNode.start);
	const decorators = state.original.slice(start, exportNode.start);
	state.replace(start, declaration.start, `export { ${specifiers.join(", ")} };\n${decorators}`);
	return true;
}
/**
* Wrap the specifiers of an `export { ... }` statement that `wrapSpecifier` picks.
*
* Each such specifier is re-pointed at a binding holding the wrapper, which means rebuilding the
* statement; the other specifiers are carried over verbatim. A binding that lives in **another**
* module is first bound under a private name (see {@link wrapForeignExport}), since an import
* binding cannot be reassigned and the `from` form has no local binding at all.
*/
function wrapSpecifierExports(state, node, wrapSpecifier) {
	const specifiers = node.specifiers ?? [];
	if (specifiers.length === 0 || require_ast.isTypeOnlyExport(node)) return;
	const sourceLiteral = node.source ? state.original.slice(node.source.start, node.source.end) : void 0;
	const prelude = [];
	const wrappedPairs = [];
	const kept = [];
	for (const specifier of specifiers) {
		const pair = require_ast.isTypeOnlyExport(specifier) ? void 0 : wrapSpecifier(specifier, sourceLiteral, prelude);
		if (pair) wrappedPairs.push(pair);
		else kept.push(state.original.slice(specifier.start, specifier.end));
	}
	if (wrappedPairs.length === 0) return;
	const statements = [...prelude, `export { ${wrappedPairs.join(", ")} };`];
	if (kept.length > 0) {
		const clause = `export { ${kept.join(", ")} }`;
		statements.push(sourceLiteral ? `${clause} from ${sourceLiteral};` : `${clause};`);
	}
	state.replace(node.start, node.end, statements.join("\n"));
}
/**
* Wrap a binding that comes from another module: imported and re-exported
* (`sourceLiteral` undefined), or re-exported directly (`export { x } from`).
* Pushes the statements that bind the wrapper onto `prelude` and returns the
* pair to export.
*/
function wrapForeignExport(state, localName, exportedAs, sourceLiteral, prelude, wrap) {
	let target = localName;
	if (sourceLiteral) {
		target = `__SENTRY_REEXPORT_${exportedAs}__`;
		prelude.push(importAs(localName, target, sourceLiteral));
	}
	const wrappedName = `__SENTRY_WRAPPED_${exportedAs}__`;
	prelude.push(`const ${wrappedName} = ${wrap(target)};`);
	state.needsImport = true;
	return `${wrappedName} as ${exportedAs}`;
}
/**
* Wrap `export default <declaration or expression>`.
*
* `export default Foo`, where `Foo` already has a wrapper binding (a class
* also exported by name), is re-pointed at that binding instead of wrapping
* twice.
*/
function wrapDefaultExport(state, node, wrap) {
	const decl = node.declaration;
	if (decl.type === "Identifier") {
		const wrappedName = state.wrappedLocals.get(decl.name);
		if (wrappedName) {
			state.replace(decl.start, decl.end, wrappedName);
			return;
		}
	}
	const source = state.original;
	const keywordsEnd = exportDefaultKeywordsEnd(source, node.start);
	const declaredName = decl.type === "ClassDeclaration" || decl.type === "FunctionDeclaration" ? decl.id?.name : void 0;
	let wrapped = "__SENTRY_DEFAULT_EXPORT__";
	if (declaredName) {
		state.remove(node.start, decl.start);
		state.insert(node.end, `\nvar __SENTRY_DEFAULT_EXPORT__ = ${declaredName};`);
		wrapped = declaredName;
	} else if (require_ast.isAnonymousFunctionOrClass(decl)) {
		const hasSemicolon = source[node.end - 1] === ";";
		state.replace(node.start, keywordsEnd, "var __SENTRY_DEFAULT_EXPORT__ = { default:");
		state.insert(hasSemicolon ? node.end - 1 : node.end, hasSemicolon ? " }.default" : " }.default;");
	} else state.replace(node.start, keywordsEnd, "var __SENTRY_DEFAULT_EXPORT__ =");
	state.insert(node.end, "\nexport { __SENTRY_DEFAULT_EXPORT__ as default };");
	state.append(`\n__SENTRY_DEFAULT_EXPORT__ = ${wrap(wrapped)};`);
	state.needsImport = true;
}
/**
* Offset just past the `default` keyword of the `export default` statement at `start`. Comments can
* sit between `export`, `default` and the expression, and may themselves contain the word `default`.
*/
function exportDefaultKeywordsEnd(source, start) {
	let index = start + 6;
	while (index < source.length && !source.startsWith("default", index)) if (source.startsWith("//", index)) {
		const lineEnd = source.indexOf("\n", index);
		index = lineEnd === -1 ? source.length : lineEnd;
	} else if (source.startsWith("/*", index)) {
		const commentEnd = source.indexOf("*/", index + 2);
		index = commentEnd === -1 ? source.length : commentEnd + 2;
	} else index++;
	return index + 7;
}
/**
* `export { handler as default }`, the form bundlers emit for a default export. The export is set
* in two steps. Right after `handler` is declared, it is bound to `handler` as-is, so a circular
* import that reads it during module evaluation gets the handler, as before the transform. At the
* end of the module, it is rebound to the wrapper, so a handler assigned or given methods later is
* wrapped as it ends up. The binding is a `var`: a read before `handler` is declared gets
* `undefined`, as it would from the bundler's own `var`, where a `const` would throw and stop the
* Worker from starting.
*
* @returns the pair to export in place of the specifier
*/
function wrapDefaultSpecifier(state, localName, declaringStatement, wrap) {
	const wrappedName = state.wrappedLocals.get(localName);
	if (wrappedName) return `${wrappedName} as default`;
	if (declaringStatement) state.insert(declaringStatement.end, `\nvar __SENTRY_DEFAULT_EXPORT__ = ${localName};`);
	state.append(`\n${declaringStatement ? "" : "var "}__SENTRY_DEFAULT_EXPORT__ = ${wrap(localName)};`);
	state.needsImport = true;
	return "__SENTRY_DEFAULT_EXPORT__ as default";
}
/**
* `export { default } from './handler'` and `export { x as default } from './handler'`.
*
* The original re-export is a live binding to the handler module's export, but the wrapper is not
* set until this module's body runs. A circular import that reads the default export before then
* gets `undefined` instead of the handler. The binding is a `var` so that the read does not throw,
* as a `const` would, and stop the Worker from starting. See `wrapDefaultSpecifier`.
*
* @returns the pair to export in place of the specifier
*/
function wrapDefaultReexport(state, localName, sourceLiteral, prelude, wrap) {
	const target = "__SENTRY_REEXPORT_default__";
	prelude.push(importAs(localName, target, sourceLiteral), `var __SENTRY_DEFAULT_EXPORT__ = ${wrap(target)};`);
	state.needsImport = true;
	return "__SENTRY_DEFAULT_EXPORT__ as default";
}
function importAs(importedName, localName, sourceLiteral) {
	return importedName === DEFAULT_IMPORT ? `import ${localName} from ${sourceLiteral};` : `import { ${importedName} as ${localName} } from ${sourceLiteral};`;
}
exports.collectDeclaringStatements = collectDeclaringStatements;
exports.collectManuallyWrappedLocals = collectManuallyWrappedLocals;
exports.collectTopLevelClasses = collectTopLevelClasses;
exports.findNamedExports = findNamedExports;
exports.wrapDefaultExport = wrapDefaultExport;
exports.wrapDefaultReexport = wrapDefaultReexport;
exports.wrapDefaultSpecifier = wrapDefaultSpecifier;
exports.wrapForeignExport = wrapForeignExport;
exports.wrapInlineExport = wrapInlineExport;
exports.wrapLocalBinding = wrapLocalBinding;
exports.wrapSpecifierExports = wrapSpecifierExports;

//# sourceMappingURL=exports.js.map