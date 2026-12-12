// src/rewriter/ast.ts
/** The declaration a top-level statement makes, looking through `export` (`export const x = ...`). */
function declarationOf(node) {
	return node.type === "ExportNamedDeclaration" ? node.declaration : node;
}
/**
* The expression a class extends, looking through parentheses and through
* an assignment that caches it. Decorator transforms emit that assignment,
* as in `class A extends (_Base = Base)`.
*/
function superClassTarget(superClass) {
	let node = superClass;
	while (node) if (node.type === "ParenthesizedExpression") node = node.expression;
	else if (node.type === "AssignmentExpression" && node.operator === "=") node = node.right;
	else break;
	return node;
}
/** Whether `node` calls `methodName`, either bare (`fn()`) or as a member (`ns.fn()`). */
function isCallToMethod(node, methodName) {
	if (node.type !== "CallExpression") return false;
	const callee = node.callee;
	if (!callee) return false;
	if (callee.type === "Identifier" && callee.name === methodName) return true;
	return callee.type === "MemberExpression" && callee.property?.type === "Identifier" && callee.property.name === methodName;
}
function isAnonymousFunctionOrClass(node) {
	if (node.type === "ArrowFunctionExpression") return true;
	return [
		"FunctionExpression",
		"FunctionDeclaration",
		"ClassExpression",
		"ClassDeclaration"
	].includes(node.type) && !node.id;
}
/** `export type { X }` or `export { type X }`, which TypeScript erases. */
function isTypeOnlyExport(node) {
	return node.exportKind === "type";
}
/** The name an export or import specifier refers to, for both `x` and `"x"`. */
function exportedName(node) {
	if (node?.type === "Identifier") return node.name;
	if (node?.type === "Literal" && typeof node.value === "string") return node.value;
}
/**
* The offset after the hashbang and the directive prologue (`'use server'`),
* where code may be inserted without changing what the module means.
*/
function directivesEnd(ast) {
	let end = ast.hashbang?.end ?? 0;
	for (const node of ast.body) {
		if (node.type !== "ExpressionStatement" || typeof node.directive !== "string") break;
		end = node.end;
	}
	return end;
}
/**
* The binding names a declaration introduces, including names inside
* destructuring patterns. `undefined` for a declaration that binds no runtime
* value (`interface`, `type`).
*/
function declaredNames(declaration) {
	switch (declaration.type) {
		case "ClassDeclaration":
		case "FunctionDeclaration": {
			const name = declaration.id?.name;
			return name ? [name] : void 0;
		}
		case "VariableDeclaration": {
			const names = [];
			for (const declarator of declaration.declarations ?? []) collectPatternNames(declarator.id, names);
			return names;
		}
		default: return;
	}
}
function collectPatternNames(pattern, names) {
	if (!pattern) return;
	const node = pattern;
	switch (node.type) {
		case "Identifier":
			if (node.name) names.push(node.name);
			break;
		case "ObjectPattern":
			for (const property of node.properties ?? []) collectPatternNames(property.type === "RestElement" ? property.argument : property.value, names);
			break;
		case "ArrayPattern":
			for (const element of node.elements ?? []) collectPatternNames(element, names);
			break;
		case "AssignmentPattern":
			collectPatternNames(node.left, names);
			break;
		case "RestElement": collectPatternNames(node.argument, names);
	}
}
/** Visit `node` and every node below it, parents first. */
function walk(node, visit) {
	if (Array.isArray(node)) {
		for (const child of node) walk(child, visit);
		return;
	}
	if (!node || typeof node !== "object" || typeof node.type !== "string") return;
	visit(node);
	for (const value of Object.values(node)) if (value && typeof value === "object") walk(value, visit);
}
exports.declarationOf = declarationOf;
exports.declaredNames = declaredNames;
exports.directivesEnd = directivesEnd;
exports.exportedName = exportedName;
exports.isAnonymousFunctionOrClass = isAnonymousFunctionOrClass;
exports.isCallToMethod = isCallToMethod;
exports.isTypeOnlyExport = isTypeOnlyExport;
exports.superClassTarget = superClassTarget;
exports.walk = walk;

//# sourceMappingURL=ast.js.map