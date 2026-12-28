import type { QueryColumnInfo } from '../../../types.js';

type NamedColumn = Pick<QueryColumnInfo, 'logicalName' | 'alias'> & Partial<Pick<QueryColumnInfo, 'displayName' | 'linkedEntityAlias'>>;

/**
 * The key of a column's values in the records. A joined table's column is stored as `alias.column`, so it is never
 * taken for a column of the main table with the same name (#2456).
 */
export function columnKey(column: NamedColumn): string {
    return column.alias || (column.linkedEntityAlias ? `${column.linkedEntityAlias}.${column.logicalName}` : column.logicalName);
}

/** The heading of a column in a grid: its display name, unless an alias or a joined table names it. */
export function columnLabel(column: NamedColumn): string {
    return column.alias || column.linkedEntityAlias ? columnKey(column) : column.displayName || column.logicalName;
}
