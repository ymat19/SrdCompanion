import type { Span } from '@sentry/core';
/**
 * Sets `db.response.returned_rows` from a pg-style result (`{ rowCount, rows, fields }`), or an array of
 * them (one per statement of a multi-statement query), summed. Sets nothing when no count is known.
 */
export declare function setReturnedRows(span: Span, results: unknown): void;
/**
 * Sets `db.response.returned_rows` from a mysql/mysql2 query result: the rows array of a read, or the
 * `OkPacket`/`ResultSetHeader` of a write, which returns no rows. A multi-statement query results in
 * an array of those, summed. Sets nothing for anything else.
 *
 * Pass the `sql` when rows may be arrays (mysql2's `rowsAsArray`).
 */
export declare function setMysqlReturnedRows(span: Span, result: unknown, sql?: string): void;
//# sourceMappingURL=returned-rows.d.ts.map