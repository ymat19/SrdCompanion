import MagicString from 'magic-string';
/** One change to a module. Positions refer to the original source. */
export interface Edit {
    start: number;
    /** Equal to `start` when the edit only adds text. */
    end: number;
    text: string;
    /** Set when the text goes to the start or the end of the module. */
    edge?: 'prepend' | 'append';
    /** The rule that made the edit, set by the rewriter after the rule ran. */
    rule?: string;
}
/** The methods a rule changes a module with. */
export interface EditList {
    edits: Edit[];
    /** Adds text before the character at `offset`, after earlier inserts. */
    insert(offset: number, text: string): void;
    /**
     * Replaces a range. An insert at either end of the range stays. A second
     * replace of the same range by the same rule replaces the first.
     */
    replace(start: number, end: number, text: string): void;
    remove(start: number, end: number): void;
    /** Adds text before all other text, and before earlier prepends. */
    prepend(text: string): void;
    /** Adds text after all other text. */
    append(text: string): void;
}
export declare function createEditList(codeLength: number): EditList;
/**
 * The first edit that an edit from index `from` on overlaps. Two edits
 * overlap when one replaces a range and the other changes text inside it.
 */
export declare function findOverlap(edits: Edit[], from: number): Edit | undefined;
/** The MagicString methods that {@link applyEditsTo} calls. */
export interface EditTarget {
    overwrite(start: number, end: number, content: string): unknown;
    remove(start: number, end: number): unknown;
    appendLeft(index: number, content: string): unknown;
    prepend(content: string): unknown;
    append(content: string): unknown;
}
/** Edits must not overlap. See {@link findOverlap}. */
export declare function applyEdits(code: string, edits: Edit[]): MagicString;
/** Applies the edits to a MagicString of the unchanged module. */
export declare function applyEditsTo(ms: EditTarget, edits: Edit[]): void;
//# sourceMappingURL=edits.d.ts.map