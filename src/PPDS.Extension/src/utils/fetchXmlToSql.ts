/**
 * Domain Service: FetchXML to SQL Transpiler
 *
 * Converts FetchXML to SQL for display and editing.
 * Provides reverse transpilation with warnings for unsupported features.
 *
 * Business Rules:
 * - FetchXML elements map to SQL clauses
 * - Unsupported features generate warnings but don't block transpilation
 * - Output SQL is a best-effort representation
 */

/**
 * Result of FetchXML to SQL transpilation.
 */
interface FetchXmlToSqlResult {
	readonly success: boolean;
	readonly sql: string;
	readonly warnings: readonly TranspilationWarning[];
	readonly error?: string;
}

/**
 * Warning for FetchXML features that cannot be fully represented in SQL.
 */
interface TranspilationWarning {
	readonly message: string;
	readonly feature: string;
}

/** The attributes of a tag, as regex source: a quoted value may hold '>'. */
const TAG_ATTRIBUTES = `(?:[^>"']|"[^"]*"|'[^']*')*?`;

/** The condition operators that buildConditionSql can write. */
const SQL_OPERATORS = new Set([
	'eq', 'ne', 'lt', 'le', 'gt', 'ge', 'like', 'not-like', 'begins-with', 'not-begin-with',
	'ends-with', 'not-end-with', 'null', 'not-null', 'in', 'not-in',
]);

/** A link-entity element of the main entity: its attribute string and what is inside it. */
interface LinkElement {
	readonly attributes: string;
	readonly content: string;
}

/**
 * Parsed attribute from FetchXML.
 */
interface ParsedAttribute {
	name: string;
	alias?: string | undefined;
	tableAlias?: string | undefined;
	/** Aggregate function: count, countcolumn, sum, avg, min, max */
	aggregate?: string | undefined;
	/** Whether this column is used for GROUP BY */
	groupby?: boolean | undefined;
	/** Whether DISTINCT is applied to this aggregate */
	distinct?: boolean | undefined;
	/** End position in XML for comment association */
	endPosition?: number | undefined;
	/** Trailing comment text */
	trailingComment?: string | undefined;
}

/**
 * Parsed link-entity from FetchXML.
 */
interface ParsedLinkEntity {
	name: string;
	from: string;
	to: string;
	alias?: string | undefined;
	linkType: string;
	attributes: ParsedAttribute[];
}

/**
 * Parsed condition from FetchXML.
 */
interface ParsedCondition {
	attribute: string;
	operator: string;
	value?: string;
	values?: string[];
	/** Whether it compares with another column (valueof) instead of a value */
	comparesColumns: boolean;
	/** End position in XML for comment association */
	endPosition?: number | undefined;
	/** Trailing comment text */
	trailingComment?: string | undefined;
}

/**
 * Parsed filter from FetchXML, with its conditions and nested filters in document order.
 */
interface ParsedFilter {
	type: 'and' | 'or';
	children: (ParsedCondition | ParsedFilter)[];
	/** End position in XML for comment association */
	endPosition?: number | undefined;
	/** Trailing comment text */
	trailingComment?: string | undefined;
}

/**
 * Parsed comment from FetchXML.
 */
interface ParsedComment {
	text: string;
	position: number;
}

/**
 * Parsed order from FetchXML.
 */
interface ParsedOrder {
	/** Attribute name for non-aggregate queries */
	attribute?: string | undefined;
	/** Alias for aggregate queries (ORDER BY alias instead of attribute) */
	alias?: string | undefined;
	descending: boolean;
	/** End position in XML for comment association */
	endPosition?: number | undefined;
	/** Trailing comment text */
	trailingComment?: string | undefined;
}

/**
 * Transpiles FetchXML to SQL strings.
 */
export class FetchXmlToSqlTranspiler {
	/**
	 * Transpiles FetchXML to SQL.
	 *
	 * @param fetchXml - The FetchXML string to transpile
	 * @returns Transpilation result with SQL and any warnings
	 */
	public transpile(fetchXml: string): FetchXmlToSqlResult {
		const warnings: TranspilationWarning[] = [];

		try {
			const trimmed = fetchXml.trim();
			if (trimmed === '') {
				return {
					success: false,
					sql: '',
					warnings: [],
					error: 'FetchXML cannot be empty',
				};
			}

			// Check for unsupported features (paging only now - we support aggregates)
			// Parse XML comments, then blank them, so that a commented-out element is not read. Positions stay.
			const comments = this.parseXmlComments(trimmed);
			const code = trimmed.replace(/<!--[\s\S]*?-->/g, (comment) => ' '.repeat(comment.length));

			// The main entity's own elements, and its link-entities apart from them
			const { own, links } = this.splitLinkEntities(code);

			this.checkUnsupportedFeatures(code, links, warnings);

			// Parse fetch element attributes; count is the page size, so TOP returns the same first page
			const top = this.extractAttribute(code, 'fetch', 'top')
				?? this.extractAttribute(code, 'fetch', 'count');
			const distinctStr = this.extractAttribute(code, 'fetch', 'distinct');
			const distinct = distinctStr?.toLowerCase() === 'true';

			// Parse entity
			const entityName = this.extractAttribute(own, 'entity', 'name');
			if (!entityName) {
				return {
					success: false,
					sql: '',
					warnings,
					error: 'Could not find entity name in FetchXML',
				};
			}

			// Parse attributes
			const hasAllAttributes = this.hasAllAttributes(own);
			const attributes = hasAllAttributes
				? []
				: this.parseAttributes(own);

			// Parse link-entities
			const linkEntities = this.parseLinkEntities(links);

			// Parse filters
			const filter = this.parseFilter(own);
			this.checkConditions(filter, warnings);

			// Parse orders
			const orders = this.parseOrders(own);

			// Associate comments with their nearest preceding elements
			const leadingComments = this.associateComments(
				trimmed,
				comments,
				attributes,
				filter,
				orders
			);

			// Build SQL
			const sql = this.buildSql({
				entityName,
				top,
				distinct,
				hasAllAttributes,
				attributes,
				linkEntities,
				filter,
				orders,
				leadingComments,
			});

			return {
				success: true,
				sql,
				warnings,
			};
		} catch (error) {
			return {
				success: false,
				sql: '',
				warnings,
				error: error instanceof Error ? error.message : 'Transpilation failed',
			};
		}
	}

	/**
	 * Checks for FetchXML features that cannot be fully represented in SQL.
	 */
	private checkUnsupportedFeatures(
		fetchXml: string,
		links: readonly LinkElement[],
		warnings: TranspilationWarning[]
	): void {
		// Check for paging - this is genuinely unsupported
		if (
			this.hasAttribute(fetchXml, 'fetch', 'page') ||
			this.hasAttribute(fetchXml, 'fetch', 'paging-cookie')
		) {
			warnings.push({
				message:
					'Paging is handled differently in SQL. Only TOP clause is supported.',
				feature: 'paging',
			});
		}

		// Check for count attribute on fetch - will be converted to TOP
		if (this.hasAttribute(fetchXml, 'fetch', 'count')) {
			warnings.push({
				message: this.hasAttribute(fetchXml, 'fetch', 'top')
					? 'The count attribute is left out; TOP comes from the top attribute.'
					: 'Count attribute will be converted to TOP.',
				feature: 'count',
			});
		}

		for (const link of links) {
			const { own, links: nested } = this.splitLinkEntities(link.content);
			const table = this.extractAttrValue(link.attributes, 'alias')
				?? this.extractAttrValue(link.attributes, 'name') ?? 'without a name';
			const leftOut = (what: string, feature: string): void => {
				warnings.push({ message: `The SQL leaves out ${what} the joined table ${table}, so it can return other rows. Add it yourself.`, feature });
			};
			if (/<condition\s/i.test(own)) leftOut('the filter on', 'link-entity-filter');
			if (nested.length > 0) leftOut('the join inside', 'nested-link-entity');
			if (/<order\s/i.test(own)) leftOut('the sort order of', 'link-entity-order');
			if (['name', 'from', 'to'].some((name) => !this.extractAttrValue(link.attributes, name))) {
				leftOut('the join to', 'link-entity-columns');
			}
			const linkType = this.extractAttrValue(link.attributes, 'link-type')?.toLowerCase() ?? 'inner';
			if (!['inner', 'outer', 'natural'].includes(linkType)) {
				warnings.push({ message: `The SQL has a plain JOIN for the joined table ${table}, not its link type '${linkType}', so it can return other rows.`, feature: 'link-type' });
			}
		}

		// Note: aggregate, distinct, groupby, and aggregate functions are now supported
	}

	/** Warns for conditions that have no SQL form here. */
	private checkConditions(filter: ParsedFilter | null, warnings: TranspilationWarning[]): void {
		for (const item of filter ? this.flatten(filter) : []) {
			if ('children' in item) continue;
			const what = item.comparesColumns ? 'comparison with another column'
				: SQL_OPERATORS.has(item.operator.toLowerCase()) ? undefined : `operator '${item.operator}'`;
			if (what) {
				warnings.push({ message: `The ${what} in the condition on ${item.attribute} has no SQL form here. Correct that condition before you run the SQL.`, feature: 'condition' });
			}
		}
	}

	/** A filter with everything inside it, at any depth. */
	private flatten(filter: ParsedFilter): (ParsedCondition | ParsedFilter)[] {
		return [filter, ...filter.children.flatMap((child) => ('children' in child ? this.flatten(child) : [child]))];
	}

	/**
	 * Separates the link-entity elements at the top level of the XML from the rest. In the rest they are
	 * blanked with spaces, so that positions stay as they are.
	 */
	private splitLinkEntities(xml: string): { own: string; links: LinkElement[] } {
		const links: LinkElement[] = [];
		const tags = new RegExp(`<(/?)link-entity(?=[\\s/>])(${TAG_ATTRIBUTES})(/?)>`, 'gi');
		let own = '';
		let copied = 0;
		let depth = 0;
		let attributes = '';
		let contentStart = 0;
		for (const tag of xml.matchAll(tags)) {
			const end = tag.index + tag[0].length;
			if (tag[1] === '/') {
				if (depth === 0) continue;
				depth--;
			} else {
				if (depth === 0) {
					own += xml.slice(copied, tag.index);
					copied = tag.index;
					attributes = tag[2] ?? '';
					contentStart = end;
				}
				if (tag[3] !== '/') depth++;
			}
			if (depth === 0) {
				links.push({ attributes, content: xml.slice(contentStart, tag.index) });
				own += ' '.repeat(end - copied);
				copied = end;
			}
		}
		return { own: own + xml.slice(copied), links };
	}

	/**
	 * Checks if an element has a specific attribute.
	 */
	private hasAttribute(
		xml: string,
		elementName: string,
		attributeName: string
	): boolean {
		const pattern = new RegExp(
			`<${elementName}[^>]*\\s${attributeName}\\s*=`,
			'i'
		);
		return pattern.test(xml);
	}

	/**
	 * Extracts an attribute value from an element.
	 */
	private extractAttribute(
		xml: string,
		elementName: string,
		attributeName: string
	): string | undefined {
		const pattern = new RegExp(
			`<${elementName}[^>]*\\s${attributeName}\\s*=\\s*["']([^"']+)["']`,
			'i'
		);
		const match = xml.match(pattern);
		return match?.[1];
	}

	/**
	 * Checks if an entity or link-entity has all-attributes.
	 */
	private hasAllAttributes(xml: string): boolean {
		// Check for all-attributes directly in entity (not in link-entity)
		const entityMatch = xml.match(
			/<entity[^>]*>([\s\S]*?)(?:<link-entity|<\/entity>)/i
		);
		if (entityMatch) {
			return /<all-attributes\s*\/?>/i.test(entityMatch[1] ?? '');
		}
		return /<all-attributes\s*\/?>/i.test(xml);
	}

	/**
	 * Parses attribute elements from the main entity.
	 * Captures end positions for comment association.
	 */
	private parseAttributes(xml: string): ParsedAttribute[] {
		const attributes: ParsedAttribute[] = [];

		// Get content of main entity (before link-entities) with its start offset
		const entityMatch = xml.match(
			/<entity[^>]*>([\s\S]*?)(?:<link-entity|<\/entity>)/i
		);
		const entityContent = entityMatch?.[1] ?? '';
		// Calculate offset: find where entity content starts in original XML
		const entityContentStart = entityMatch?.index !== undefined
			? xml.indexOf(entityContent, entityMatch.index)
			: 0;

		// Parse attribute elements
		const attrPattern =
			/<attribute\s+([^>]*?)(?:\/>|>)/gi;
		let match;

		while ((match = attrPattern.exec(entityContent)) !== null) {
			const attrString = match[1] ?? '';
			const name = this.extractAttrValue(attrString, 'name');
			const alias = this.extractAttrValue(attrString, 'alias');
			const aggregate = this.extractAttrValue(attrString, 'aggregate');
			const groupbyStr = this.extractAttrValue(attrString, 'groupby');
			const distinctStr = this.extractAttrValue(attrString, 'distinct');

			if (name) {
				// Calculate end position in original XML
				const endPosition = entityContentStart + match.index + match[0].length;
				attributes.push({
					name,
					alias,
					aggregate,
					groupby: groupbyStr?.toLowerCase() === 'true',
					distinct: distinctStr?.toLowerCase() === 'true',
					endPosition,
				});
			}
		}

		return attributes;
	}

	/**
	 * Extracts attribute value from an attribute string.
	 */
	private extractAttrValue(
		attrString: string,
		attrName: string
	): string | undefined {
		// Try double-quoted value first, then single-quoted
		// This correctly handles apostrophes in double-quoted values like value="O'Brien"
		const doubleQuotePattern = new RegExp(
			`${attrName}\\s*=\\s*"([^"]*)"`,
			'i'
		);
		const doubleMatch = attrString.match(doubleQuotePattern);
		if (doubleMatch) {
			return this.decodeXml(doubleMatch[1] ?? '');
		}

		const singleQuotePattern = new RegExp(
			`${attrName}\\s*=\\s*'([^']*)'`,
			'i'
		);
		const singleMatch = attrString.match(singleQuotePattern);
		return singleMatch ? this.decodeXml(singleMatch[1] ?? '') : undefined;
	}

	/** Replaces XML character references, such as &amp; and &#39;, by their characters. */
	private decodeXml(text: string): string {
		const named: Record<string, string> = { amp: '&', lt: '<', gt: '>', quot: '"', apos: "'" };
		return text.replace(/&(?:#(\d{1,7})|#x([\da-f]{1,6})|(amp|lt|gt|quot|apos));/gi, (whole, decimal?: string, hex?: string, name?: string) => {
			if (name) return named[name.toLowerCase()] ?? whole;
			const code = decimal ? parseInt(decimal, 10) : parseInt(hex ?? '', 16);
			return code <= 0x10ffff ? String.fromCodePoint(code) : whole;
		});
	}

	/**
	 * Parses link-entity elements.
	 */
	private parseLinkEntities(links: readonly LinkElement[]): ParsedLinkEntity[] {
		const linkEntities: ParsedLinkEntity[] = [];

		for (const link of links) {
			const attrString = link.attributes;
			// Joins inside this one are left out, with a warning
			const content = this.splitLinkEntities(link.content).own;

			const name = this.extractAttrValue(attrString, 'name');
			const from = this.extractAttrValue(attrString, 'from');
			const to = this.extractAttrValue(attrString, 'to');
			const alias = this.extractAttrValue(attrString, 'alias');
			const linkType = this.extractAttrValue(attrString, 'link-type') ?? 'inner';

			if (name && from && to) {
				// Parse attributes within link-entity
				const attributes = this.parseLinkEntityAttributes(content);

				linkEntities.push({
					name,
					from,
					to,
					alias,
					linkType,
					attributes,
				});
			}
		}

		return linkEntities;
	}

	/**
	 * Parses attributes within a link-entity.
	 */
	private parseLinkEntityAttributes(content: string): ParsedAttribute[] {
		const attributes: ParsedAttribute[] = [];

		// Check for all-attributes
		if (/<all-attributes\s*\/?>/i.test(content)) {
			// Return empty to indicate SELECT * for this entity
			return [];
		}

		const attrPattern = /<attribute\s+([^>]*?)(?:\/>|>)/gi;
		let match;

		while ((match = attrPattern.exec(content)) !== null) {
			const attrString = match[1] ?? '';
			const name = this.extractAttrValue(attrString, 'name');
			const alias = this.extractAttrValue(attrString, 'alias');

			if (name) {
				attributes.push({ name, alias });
			}
		}

		return attributes;
	}

	/**
	 * Parses the filters of the main entity, with nested filters as a tree.
	 * Several filters next to each other all apply, so they are joined with AND.
	 * Captures end positions for comment association.
	 */
	private parseFilter(xml: string): ParsedFilter | null {
		const root: ParsedFilter = { type: 'and', children: [] };
		const open = [root];
		const tags = new RegExp(
			`<condition\\s(${TAG_ATTRIBUTES})(?:/>|>([\\s\\S]*?)</condition\\s*>)|<filter(?=[\\s/>])(${TAG_ATTRIBUTES})(/?)>|</filter\\s*>`,
			'gi'
		);

		for (const tag of xml.matchAll(tags)) {
			const parent = open[open.length - 1] ?? root;
			const endPosition = tag.index + tag[0].length;
			if (tag[1] !== undefined) {
				const condition = this.parseCondition(tag[1], tag[2], endPosition);
				if (condition) parent.children.push(condition);
			} else if (tag[3] !== undefined) {
				const type = this.extractAttrValue(tag[3], 'type')?.toLowerCase() === 'or' ? 'or' : 'and';
				const filter: ParsedFilter = { type, children: [], endPosition };
				parent.children.push(filter);
				if (tag[4] !== '/') open.push(filter);
			} else if (open.length > 1) {
				parent.endPosition = endPosition;
				open.pop();
			}
		}

		const [only] = root.children;
		if (root.children.length === 1 && only && 'children' in only) return only;
		return root.children.length > 0 ? root : null;
	}

	/**
	 * Parses a condition element from its attributes and what is inside it.
	 */
	private parseCondition(attrString: string, content: string | undefined, endPosition: number): ParsedCondition | null {
		const attribute = this.extractAttrValue(attrString, 'attribute');
		const operator = this.extractAttrValue(attrString, 'operator');
		if (!attribute || !operator) return null;

		// entityname puts a condition of the main filter on a joined table
		const table = this.extractAttrValue(attrString, 'entityname');
		const condition: ParsedCondition = {
			attribute: table ? `${table}.${attribute}` : attribute,
			operator,
			comparesColumns: this.extractAttrValue(attrString, 'valueof') !== undefined,
			endPosition,
		};
		const value = this.extractAttrValue(attrString, 'value');
		if (value !== undefined) {
			condition.value = value;
		}

		// Parse values for IN operator
		const values = this.parseConditionValues(content ?? '');
		if (values.length > 0) {
			condition.values = values;
		}
		return condition;
	}

	/**
	 * Parses value elements inside a condition.
	 */
	private parseConditionValues(content: string): string[] {
		const values: string[] = [];
		const valuePattern = /<value[^>]*>([^<]*)<\/value>/gi;
		let match;

		while ((match = valuePattern.exec(content)) !== null) {
			const value = match[1];
			if (value !== undefined) {
				values.push(this.decodeXml(value));
			}
		}

		return values;
	}

	/**
	 * Parses XML comments from FetchXML.
	 * Extracts all <!-- ... --> comments with their positions.
	 */
	private parseXmlComments(xml: string): ParsedComment[] {
		const comments: ParsedComment[] = [];
		const commentPattern = /<!--([\s\S]*?)-->/g;
		let match;

		while ((match = commentPattern.exec(xml)) !== null) {
			const text = match[1]?.trim() ?? '';
			if (text.length > 0) {
				// Handle multi-line comments - split into separate lines
				const lines = text.split('\n').map((line) => line.trim()).filter((line) => line);
				for (const line of lines) {
					comments.push({
						text: line,
						position: match.index,
					});
				}
			}
		}

		return comments;
	}

	/**
	 * Parses order elements.
	 * Captures end positions for comment association.
	 * Supports both 'attribute' (regular queries) and 'alias' (aggregate queries).
	 */
	private parseOrders(xml: string): ParsedOrder[] {
		const orders: ParsedOrder[] = [];
		const orderPattern = /<order\s+([^>]*?)\/?>/gi;
		let match;

		while ((match = orderPattern.exec(xml)) !== null) {
			const attrString = match[1] ?? '';
			const attribute = this.extractAttrValue(attrString, 'attribute');
			const alias = this.extractAttrValue(attrString, 'alias');
			const descendingStr = this.extractAttrValue(attrString, 'descending');

			// Accept order if it has either attribute or alias
			if (attribute || alias) {
				// Calculate end position
				const endPosition = match.index + match[0].length;
				orders.push({
					attribute,
					alias,
					descending: descendingStr?.toLowerCase() === 'true',
					endPosition,
				});
			}
		}

		return orders;
	}

	/**
	 * Associates comments with their nearest preceding elements.
	 * Comments appearing before <fetch> are returned as leading comments.
	 * Comments appearing after elements are attached to those elements.
	 *
	 * @returns Leading comments (those before <fetch>)
	 */
	private associateComments(
		xml: string,
		comments: ParsedComment[],
		attributes: ParsedAttribute[],
		filter: ParsedFilter | null,
		orders: ParsedOrder[]
	): ParsedComment[] {
		if (comments.length === 0) {
			return [];
		}

		// Find where <fetch> starts - comments before this are leading comments
		const fetchStart = xml.indexOf('<fetch');
		const leadingComments: ParsedComment[] = [];

		// Collect all elements with positions, sorted by position
		interface PositionedElement {
			endPosition: number;
			element: ParsedAttribute | ParsedCondition | ParsedFilter | ParsedOrder;
		}
		const elements: PositionedElement[] = [];

		for (const attr of attributes) {
			if (attr.endPosition !== undefined) {
				elements.push({ endPosition: attr.endPosition, element: attr });
			}
		}

		if (filter) {
			// The conditions, and the filters themselves (for comments after </filter>)
			for (const item of this.flatten(filter)) {
				if (item.endPosition !== undefined) {
					elements.push({ endPosition: item.endPosition, element: item });
				}
			}
		}

		for (const order of orders) {
			if (order.endPosition !== undefined) {
				elements.push({ endPosition: order.endPosition, element: order });
			}
		}

		// Sort elements by end position
		elements.sort((a, b) => a.endPosition - b.endPosition);

		// Associate each comment with the nearest preceding element
		for (const comment of comments) {
			if (comment.position < fetchStart) {
				// Comment is before <fetch> - it's a leading comment
				leadingComments.push(comment);
				continue;
			}

			// Find the element that ends just before this comment
			let bestMatch: PositionedElement | undefined;
			for (const elem of elements) {
				if (elem.endPosition <= comment.position) {
					bestMatch = elem;
				} else {
					break; // Elements are sorted, no need to continue
				}
			}

			if (bestMatch) {
				// Attach comment to the element
				bestMatch.element.trailingComment = comment.text;
			}
		}

		return leadingComments;
	}

	/**
	 * Builds SQL from parsed FetchXML components.
	 * Generates multi-line SQL with inline comments for better readability.
	 */
	private buildSql(params: {
		entityName: string;
		top?: string | undefined;
		distinct?: boolean | undefined;
		hasAllAttributes: boolean;
		attributes: ParsedAttribute[];
		linkEntities: ParsedLinkEntity[];
		filter: ParsedFilter | null;
		orders: ParsedOrder[];
		leadingComments?: ParsedComment[];
	}): string {
		const lines: string[] = [];

		// Leading comments (before SELECT)
		if (params.leadingComments && params.leadingComments.length > 0) {
			for (const comment of params.leadingComments) {
				lines.push(`-- ${comment.text}`);
			}
		}

		// SELECT clause with optional DISTINCT and TOP
		let selectLine = params.distinct ? 'SELECT DISTINCT' : 'SELECT';
		if (params.top) {
			selectLine += ` TOP ${params.top}`;
		}
		lines.push(selectLine);

		// Columns - each on its own line with indentation
		const columnLines = this.buildMultilineColumnList(params);
		lines.push(...columnLines);

		// FROM clause
		lines.push(`FROM ${params.entityName}`);

		// JOINs - each on its own line
		for (const link of params.linkEntities) {
			const joinType = link.linkType === 'outer' ? 'LEFT JOIN' : 'JOIN';
			const aliasClause = link.alias ? ` ${link.alias}` : '';
			lines.push(
				`${joinType} ${link.name}${aliasClause} ON ${link.alias ?? link.name}.${link.from} = ${params.entityName}.${link.to}`
			);
		}

		// WHERE clause - with inline comments on conditions
		if (params.filter) {
			const whereLines = this.buildMultilineWhereClause(params.filter);
			if (whereLines.length > 0) {
				lines.push(...whereLines);
			}
		}

		// GROUP BY clause
		const groupByColumns = params.attributes.filter((attr) => attr.groupby);
		if (groupByColumns.length > 0) {
			const groupByList = groupByColumns.map((attr) => attr.name).join(', ');
			lines.push(`GROUP BY ${groupByList}`);
		}

		// ORDER BY clause - with inline comments
		if (params.orders.length > 0) {
			const orderLines = this.buildMultilineOrderByClause(params.orders);
			lines.push(...orderLines);
		}

		return lines.join('\n');
	}

	/**
	 * Builds multi-line column list with inline comments.
	 */
	private buildMultilineColumnList(params: {
		hasAllAttributes: boolean;
		attributes: ParsedAttribute[];
		linkEntities: ParsedLinkEntity[];
	}): string[] {
		const lines: string[] = [];

		if (params.hasAllAttributes && params.linkEntities.length === 0) {
			lines.push('  *');
			return lines;
		}

		// Collect all column expressions with their comments
		interface ColumnEntry {
			expression: string;
			comment?: string | undefined;
		}
		const columns: ColumnEntry[] = [];

		// Main entity columns
		if (params.hasAllAttributes) {
			columns.push({ expression: '*' });
		} else {
			for (const attr of params.attributes) {
				const columnExpr = this.buildColumnExpression(attr);
				columns.push({ expression: columnExpr, comment: attr.trailingComment });
			}
		}

		// Link entity columns
		for (const link of params.linkEntities) {
			const prefix = link.alias ?? link.name;
			if (link.attributes.length === 0) {
				columns.push({ expression: `${prefix}.*` });
			} else {
				for (const attr of link.attributes) {
					const col = `${prefix}.${attr.name}`;
					if (attr.alias) {
						columns.push({ expression: `${col} AS ${attr.alias}`, comment: attr.trailingComment });
					} else {
						columns.push({ expression: col, comment: attr.trailingComment });
					}
				}
			}
		}

		// Format columns - last one without comma
		for (let i = 0; i < columns.length; i++) {
			const col = columns[i];
			if (col === undefined) continue;

			const isLast = i === columns.length - 1;
			let line = `  ${col.expression}${isLast ? '' : ','}`;

			if (col.comment) {
				line += ` -- ${col.comment}`;
			}

			lines.push(line);
		}

		// If no columns, default to *
		if (lines.length === 0) {
			lines.push('  *');
		}

		return lines;
	}

	/**
	 * Builds multi-line WHERE clause with inline comments.
	 */
	private buildMultilineWhereClause(filter: ParsedFilter): string[] {
		const lines: string[] = [];

		const connector = filter.type === 'or' ? 'OR' : 'AND';

		for (const child of filter.children) {
			// A nested filter goes on one line, so its comments follow at the end of that line
			const nested = 'children' in child;
			const conditionSql = nested ? this.buildFilterGroup(child) : this.buildConditionSql(child);
			if (!conditionSql) continue;

			// First condition starts with WHERE, subsequent conditions with AND/OR
			let line = lines.length === 0 ? `WHERE ${conditionSql}` : `  ${connector} ${conditionSql}`;

			for (const item of nested ? this.flatten(child) : [child]) {
				if (item.trailingComment) {
					line += ` -- ${item.trailingComment}`;
				}
			}

			lines.push(line);
		}

		// Add filter-level trailing comment after all conditions
		if (filter.trailingComment && lines.length > 0) {
			// Append to the last condition line
			lines[lines.length - 1] += ` -- ${filter.trailingComment}`;
		}

		return lines;
	}

	/**
	 * Builds a nested filter as one expression, in parentheses when it joins several parts.
	 */
	private buildFilterGroup(filter: ParsedFilter): string {
		const parts = filter.children
			.map((child) => ('children' in child ? this.buildFilterGroup(child) : this.buildConditionSql(child)))
			.filter((part) => part !== '');
		return parts.length > 1 ? `(${parts.join(filter.type === 'or' ? ' OR ' : ' AND ')})` : parts[0] ?? '';
	}

	/**
	 * Builds multi-line ORDER BY clause with inline comments.
	 * Uses alias for aggregate queries, attribute for regular queries.
	 */
	private buildMultilineOrderByClause(orders: ParsedOrder[]): string[] {
		const lines: string[] = [];

		for (let i = 0; i < orders.length; i++) {
			const order = orders[i];
			if (order === undefined) continue;

			const direction = order.descending ? 'DESC' : 'ASC';
			const isLast = i === orders.length - 1;
			// Use alias for aggregate queries, attribute for regular queries
			const orderColumn = order.alias ?? order.attribute;

			let line: string;
			if (i === 0) {
				// First order starts with ORDER BY
				line = `ORDER BY ${orderColumn} ${direction}${isLast ? '' : ','}`;
			} else {
				// Subsequent orders with indentation
				line = `  ${orderColumn} ${direction}${isLast ? '' : ','}`;
			}

			// Add trailing comment if present
			if (order.trailingComment) {
				line += ` -- ${order.trailingComment}`;
			}

			lines.push(line);
		}

		return lines;
	}

	/**
	 * Builds a single column expression, wrapping in aggregate function if needed.
	 */
	private buildColumnExpression(attr: ParsedAttribute): string {
		let expr: string;

		if (attr.aggregate) {
			// Build aggregate function expression
			expr = this.buildAggregateExpression(attr);
		} else {
			// Regular column reference
			expr = attr.name;
		}

		// Add alias if present
		if (attr.alias) {
			return `${expr} AS ${attr.alias}`;
		}

		return expr;
	}

	/**
	 * Builds an aggregate function expression.
	 * Maps FetchXML aggregate types to SQL aggregate functions.
	 */
	private buildAggregateExpression(attr: ParsedAttribute): string {
		const aggType = attr.aggregate?.toLowerCase();
		const distinctKeyword = attr.distinct ? 'DISTINCT ' : '';

		switch (aggType) {
			case 'count':
				// In FetchXML, aggregate="count" is used for COUNT(*)
				// The column name is just a placeholder (usually the primary key)
				return 'COUNT(*)';

			case 'countcolumn':
				// COUNT(column) - counts non-null values
				return `COUNT(${distinctKeyword}${attr.name})`;

			case 'sum':
				return `SUM(${distinctKeyword}${attr.name})`;

			case 'avg':
				return `AVG(${distinctKeyword}${attr.name})`;

			case 'min':
				return `MIN(${attr.name})`;

			case 'max':
				return `MAX(${attr.name})`;

			default:
				// Unknown aggregate, just use the column name
				return attr.name;
		}
	}

	/**
	 * Builds SQL for a single condition.
	 */
	private buildConditionSql(condition: ParsedCondition): string {
		const attr = condition.attribute;
		const op = condition.operator.toLowerCase();
		const value = condition.value;

		switch (op) {
			case 'eq':
				return `${attr} = ${this.formatValue(value)}`;
			case 'ne':
				return `${attr} <> ${this.formatValue(value)}`;
			case 'lt':
				return `${attr} < ${this.formatValue(value)}`;
			case 'le':
				return `${attr} <= ${this.formatValue(value)}`;
			case 'gt':
				return `${attr} > ${this.formatValue(value)}`;
			case 'ge':
				return `${attr} >= ${this.formatValue(value)}`;
			case 'like':
				return `${attr} LIKE ${this.formatValue(value)}`;
			case 'not-like':
				return `${attr} NOT LIKE ${this.formatValue(value)}`;
			case 'begins-with':
				return `${attr} LIKE ${this.formatValue((value ?? '') + '%')}`;
			case 'not-begin-with':
				return `${attr} NOT LIKE ${this.formatValue((value ?? '') + '%')}`;
			case 'ends-with':
				return `${attr} LIKE ${this.formatValue('%' + (value ?? ''))}`;
			case 'not-end-with':
				return `${attr} NOT LIKE ${this.formatValue('%' + (value ?? ''))}`;
			case 'null':
				return `${attr} IS NULL`;
			case 'not-null':
				return `${attr} IS NOT NULL`;
			case 'in':
				if (condition.values && condition.values.length > 0) {
					const vals = condition.values.map((v) => this.formatValue(v)).join(', ');
					return `${attr} IN (${vals})`;
				}
				return `${attr} IN (${this.formatValue(value)})`;
			case 'not-in':
				if (condition.values && condition.values.length > 0) {
					const vals = condition.values.map((v) => this.formatValue(v)).join(', ');
					return `${attr} NOT IN (${vals})`;
				}
				return `${attr} NOT IN (${this.formatValue(value)})`;
			default:
				// For unknown operators, try a basic format
				return `${attr} ${op.toUpperCase()} ${this.formatValue(value)}`;
		}
	}

	/**
	 * Formats a value for SQL output.
	 */
	private formatValue(value: string | undefined): string {
		if (value === undefined) {
			return "''";
		}

		// Check if it's a number
		if (/^-?\d+(\.\d+)?$/.test(value)) {
			return value;
		}

		// Escape single quotes and wrap in quotes
		return `'${value.replace(/'/g, "''")}'`;
	}
}
