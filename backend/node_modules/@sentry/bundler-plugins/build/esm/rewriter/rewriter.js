import { basename } from "node:path";
import { applyEdits, applyEditsTo, createEditList, findOverlap } from "./edits.js";
import { bundlerParser, isParserLoading, loadParser, parseModule } from "./parse.js";
import { createReport, formatReport } from "./report.js";
import { generateMap } from "./source-map.js";
// src/rewriter/rewriter.ts
function createRewriteState(code) {
	return {
		...createEditList(code.length),
		original: code,
		needsImport: false,
		wrappedLocals: /* @__PURE__ */ new Map(),
		imports: /* @__PURE__ */ new Set(),
		report: createReport()
	};
}
var ParseFailure = class extends Error {};
function createCallSiteRewriter(rules, options = {}) {
	const warnDropped = (message) => (options.logger ?? console).warn(message);
	const rewrite = (matching, code, id, parse, plugin, meta) => {
		let ast;
		let parseFailure;
		const state = createRewriteState(code);
		const ctx = {
			get ast() {
				if (parseFailure) throw parseFailure;
				try {
					return ast ?? (ast = parse(code, id));
				} catch {
					throw parseFailure = new ParseFailure();
				}
			},
			code,
			id,
			state,
			plugin
		};
		const finish = () => {
			const warning = formatReport(state.report, id);
			if (warning) options.logger?.warn(warning);
			if (state.edits.length === 0) return null;
			if (meta?.magicString) {
				applyEditsTo(meta.magicString, state.edits);
				return { code: meta.magicString };
			}
			const ms = applyEdits(code, state.edits);
			if (!ms.hasChanged()) return null;
			return {
				code: ms.toString(),
				map: generateMap(ms, code, id, options.mapNames ? ast : void 0)
			};
		};
		const pending = applyRules(matching, ctx, 0, warnDropped);
		return pending ? pending.then(finish) : finish();
	};
	return { transform(code, id, context, meta) {
		const matching = rules.filter((rule) => matches(rule.include, code, id, context?.environment?.name));
		if (matching.length === 0) return null;
		const parse = options.parse ?? bundlerParser(context) ?? parseModule;
		if (isParserLoading()) return loadParser().then(() => rewrite(matching, code, id, parse, context, meta));
		return rewrite(matching, code, id, parse, context, meta);
	} };
}
function matches(include, code, id, environment) {
	if (include.id && !include.id.test(id)) return false;
	if (include.basename && !include.basename.test(basename(id))) return false;
	if (include.exclude?.test(id)) return false;
	if (typeof include.environment === "string" && include.environment !== environment) return false;
	if (typeof include.environment === "function" && !include.environment(environment)) return false;
	if (include.contains && !include.contains.every((substring) => code.includes(substring))) return false;
	if (include.code && !include.code.test(code)) return false;
	return true;
}
/** Applies the rules in order, staying synchronous until a rule returns a promise. */
function applyRules(rules, ctx, from, warn) {
	for (let index = from; index < rules.length; index++) {
		const rule = rules[index];
		const { editCount, restore } = snapshot(ctx.state);
		const drop = (reason) => {
			restore();
			warn(`[Sentry] Skipped the "${rule.name}" rule in ${ctx.id}: ${reason}`);
		};
		const fail = (error) => {
			if (error instanceof ParseFailure) restore();
			else drop(error instanceof Error ? error.message : String(error));
		};
		const settle = () => {
			const overlapped = findOverlap(ctx.state.edits, editCount);
			if (overlapped) {
				drop(`its edits overlap ${overlapped.rule ? `those of the "${overlapped.rule}" rule` : "each other"}.`);
				return;
			}
			for (const edit of ctx.state.edits.slice(editCount)) edit.rule = rule.name;
		};
		let pending;
		try {
			pending = rule.apply(ctx);
		} catch (error) {
			fail(error);
			continue;
		}
		if (pending instanceof Promise) return pending.then(settle, fail).then(() => applyRules(rules, ctx, index + 1, warn));
		settle();
	}
}
/** `restore` puts the state back as it is now. */
function snapshot(state) {
	const editCount = state.edits.length;
	const { needsImport } = state;
	const wrappedLocals = new Map(state.wrappedLocals);
	const imports = new Set(state.imports);
	const report = {
		wrapped: [...state.report.wrapped],
		skipped: [...state.report.skipped],
		alreadyWrapped: [...state.report.alreadyWrapped]
	};
	return {
		editCount,
		restore: () => {
			state.edits.length = editCount;
			Object.assign(state, {
				needsImport,
				wrappedLocals,
				imports,
				report
			});
		}
	};
}
export { createCallSiteRewriter, createRewriteState };

//# sourceMappingURL=rewriter.js.map