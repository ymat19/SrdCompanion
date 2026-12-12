const require_runtime = require("../_virtual/_rolldown/runtime.js");
let magic_string = require("magic-string");
magic_string = require_runtime.__toESM(magic_string);
// src/rewriter/edits.ts
function createEditList(codeLength) {
	const edits = [];
	const replace = (start, end, text) => {
		const earlier = edits.find((edit) => !edit.rule && edit.start === start && edit.end === end && start < end);
		if (earlier) earlier.text = text;
		else edits.push({
			start,
			end,
			text
		});
	};
	return {
		edits,
		insert: (offset, text) => void edits.push({
			start: offset,
			end: offset,
			text
		}),
		replace,
		remove: (start, end) => replace(start, end, ""),
		prepend: (text) => void edits.push({
			start: 0,
			end: 0,
			text,
			edge: "prepend"
		}),
		append: (text) => void edits.push({
			start: codeLength,
			end: codeLength,
			text,
			edge: "append"
		})
	};
}
/**
* The first edit that an edit from index `from` on overlaps. Two edits
* overlap when one replaces a range and the other changes text inside it.
*/
function findOverlap(edits, from) {
	const ranges = edits.filter(isRange);
	if (ranges.length === 0) return void 0;
	for (const edit of edits.slice(from)) {
		const overlapped = (isRange(edit) ? edits : ranges).find((other) => other !== edit && edit.start < other.end && other.start < edit.end);
		if (overlapped) return overlapped;
	}
}
/** Edits must not overlap. See {@link findOverlap}. */
function applyEdits(code, edits) {
	const ms = new magic_string.default(code);
	applyEditsTo(ms, edits);
	return ms;
}
/** Applies the edits to a MagicString of the unchanged module. */
function applyEditsTo(ms, edits) {
	for (const edit of edits) {
		if (!isRange(edit)) continue;
		if (edit.text) ms.overwrite(edit.start, edit.end, edit.text);
		else ms.remove(edit.start, edit.end);
	}
	for (const edit of edits) {
		if (isRange(edit)) continue;
		if (edit.edge === "prepend") ms.prepend(edit.text);
		else if (edit.edge === "append") ms.append(edit.text);
		else ms.appendLeft(edit.start, edit.text);
	}
}
function isRange(edit) {
	return edit.start < edit.end;
}
exports.applyEdits = applyEdits;
exports.applyEditsTo = applyEditsTo;
exports.createEditList = createEditList;
exports.findOverlap = findOverlap;

//# sourceMappingURL=edits.js.map