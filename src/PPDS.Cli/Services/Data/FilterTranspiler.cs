using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Cli.Services.Query.Parsing;

namespace PPDS.Cli.Services.Data;

/// <summary>
/// Translates the SQL-like filter of <c>data schema --filter</c> into the FetchXML <c>&lt;filter&gt;</c> stored in the
/// migration schema, which <c>data export</c> (and <c>data copy</c>) then send to Dataverse as they are.
/// </summary>
/// <remarks>
/// The translation is exact or it is refused (#1923). The filter is parsed as one SQL boolean condition and walked
/// over a closed allow-list: a column compared with a literal (<c>=</c>, <c>&lt;&gt;</c>, <c>!=</c>, <c>&lt;</c>,
/// <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>), <c>[NOT] IN</c> with literals, <c>[NOT] LIKE</c> with a quoted pattern,
/// <c>IS [NOT] NULL</c> and <c>[NOT] BETWEEN</c> with literals, joined by <c>AND</c>, <c>OR</c>, <c>NOT</c> and
/// parentheses. Anything else is refused with a <see cref="PpdsException"/> that names the part, before anything is
/// read from or written to Dataverse; nothing is left out. <c>NOT</c> is pushed down to the conditions by De Morgan's
/// laws and the negated operator. A negative operator (<c>&lt;&gt;</c>, <c>NOT IN</c>, <c>NOT LIKE</c>,
/// <c>NOT BETWEEN</c>) is paired with a <c>not-null</c> condition, because FetchXML's <c>ne</c> and <c>not-*</c>
/// operators also match a row whose column is NULL, which SQL's never do.
/// What a value means can depend on the type of its column, which only the table's metadata tells: after connecting
/// and before the schema is generated or written, <see cref="CheckColumnsAsync"/> refuses a column the table does not
/// have, a date and time value in any form other than the one its column's behaviour fixes, and a value on a number
/// column that is not a plain number in the invariant form (#2029). Values compared with every other column type are
/// stored as typed.
/// </remarks>
public static class FilterTranspiler
{
    private static readonly Regex EntityNamePattern = new(@"^[a-z_][a-z0-9_]*$", RegexOptions.Compiled);


    private const string Supported =
        "Supported: a column compared with a number or quoted text (=, <>, !=, <, <=, >, >=), " +
        "column [NOT] IN (values), column [NOT] LIKE 'pattern', column IS [NOT] NULL, " +
        "column [NOT] BETWEEN value AND value, joined by AND, OR, NOT and parentheses.";

    /// <summary>
    /// Translates a SQL WHERE condition to a FetchXML filter element string that selects exactly the rows the
    /// condition selects, or refuses it.
    /// </summary>
    /// <param name="entityName">The entity logical name.</param>
    /// <param name="expression">The SQL WHERE condition (e.g., "statecode = 0").</param>
    /// <returns>The FetchXML filter XML string.</returns>
    /// <exception cref="PpdsException">
    /// The entity name is not a logical name (<see cref="ErrorCodes.Validation.InvalidValue"/>), the condition does not
    /// parse (<see cref="ErrorCodes.Query.ParseError"/>), or a part of it cannot be stored exactly
    /// (<see cref="ErrorCodes.Validation.InvalidValue"/>).
    /// </exception>
    public static string TranspileToFetchXmlFilter(string entityName, string expression)
    {
        if (!EntityNamePattern.IsMatch(entityName))
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"Invalid entity name \"{entityName}\". Entity names must match [a-z_][a-z0-9_]*.");
        }

        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"The filter for '{entityName}' is empty. Give a condition, or leave out --filter for this table to export all its records.");
        }

        return SqlTextThread.Run(expression, $"The filter for '{entityName}'", ErrorCodes.Validation.InvalidValue,
            () => TranspileCore(entityName, expression), "Split the work into several commands.");
    }

    private static string TranspileCore(string entityName, string expression)
    {
        var condition = Parse(entityName, expression);
        var translated = new Translator(entityName).Translate(condition, negate: false);

        var root = translated.Name == "filter"
            ? translated
            : new XElement("filter", new XAttribute("type", "and"), translated);

        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>A UTC date and time, with optional fractional seconds: the one form for a user-local column.</summary>
    private static readonly Regex UtcDateTimePattern = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?Z$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A date and time without a zone: the one form for a time-zone-independent column.</summary>
    private static readonly Regex ZonelessDateTimePattern = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A calendar date: the one form for a date-only column.</summary>
    private static readonly Regex DateOnlyPattern = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] DateTimeFormats =
        { "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd" };

    /// <summary>
    /// Reads the columns of each table that has a filter and checks every filter against them (#1923): see
    /// <see cref="CheckColumns"/>. Called after connecting and before the schema is generated or written.
    /// </summary>
    /// <param name="metadata">The metadata service of the connected environment.</param>
    /// <param name="entityFilters">The stored FetchXML filter of each table, from <see cref="TranspileToFetchXmlFilter"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsException">
    /// A filter names a column the table does not have, or a value does not suit its date and time or number column
    /// (<see cref="ErrorCodes.Validation.InvalidValue"/>); or the table's columns could not be read
    /// (<see cref="ErrorCodes.Query.ExecutionFailed"/>, or the code of a connection or sign-in that failed).
    /// </exception>
    public static async Task CheckColumnsAsync(
        IMetadataQueryService metadata,
        IReadOnlyDictionary<string, string> entityFilters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(entityFilters);

        foreach (var (entityName, fetchXmlFilter) in entityFilters)
        {
            IReadOnlyList<AttributeMetadataDto> attributes;
            try
            {
                attributes = await metadata.GetAttributesAsync(entityName, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException)
            {
                throw new PpdsException(
                    ExceptionMapper.CodeOfFailedRead(ex),
                    $"The columns of '{entityName}' could not be read, so its --filter cannot be checked: {ex.Message} " +
                    "No record was read and the schema file was not written.",
                    ex);
            }

            CheckColumns(entityName, fetchXmlFilter, attributes);
        }
    }

    /// <summary>
    /// Checks a stored filter against the table's columns (#1923). Every column it names must exist. A value compared
    /// with a date and time column must be the one form whose meaning does not depend on the time zone or culture of the
    /// user who runs the export, which depends on the column's behaviour:
    /// <list type="bullet">
    /// <item>User local (stored in UTC, shown in the user's time zone): <c>yyyy-MM-ddTHH:mm:ssZ</c>, optionally with 1 to 7
    /// digits of fractional seconds before the <c>Z</c>.</item>
    /// <item>Date only (a calendar date, no time zone): <c>yyyy-MM-dd</c>.</item>
    /// <item>Time-zone independent (stored and shown as entered): <c>yyyy-MM-ddTHH:mm:ss</c>, optionally with fractional
    /// seconds, without a zone.</item>
    /// <item>A behaviour that is missing or unknown: no value is admitted (null tests still are).</item>
    /// </list>
    /// <c>LIKE</c> on a date and time column is refused. A value compared with a whole-number (Integer, BigInt) column
    /// must be ASCII digits with an optional minus sign; with a decimal, floating-point (Double) or currency (Money)
    /// column, the same with an optional <c>.</c> and digits (#2029). <c>LIKE</c> on a number column is refused. Values
    /// compared with every other column type are stored as typed.
    /// </summary>
    /// <param name="entityName">The table's logical name.</param>
    /// <param name="fetchXmlFilter">The stored FetchXML filter.</param>
    /// <param name="attributes">The table's columns.</param>
    /// <exception cref="PpdsException">
    /// A column does not exist or a value does not suit its date and time or number column
    /// (<see cref="ErrorCodes.Validation.InvalidValue"/>).
    /// </exception>
    public static void CheckColumns(string entityName, string fetchXmlFilter, IEnumerable<AttributeMetadataDto> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);

        var byName = new Dictionary<string, AttributeMetadataDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in attributes)
            byName.TryAdd(attribute.LogicalName, attribute);

        const string notWritten = "No record was read and the schema file was not written.";

        foreach (var condition in XElement.Parse(fetchXmlFilter).Descendants("condition"))
        {
            var column = (string)condition.Attribute("attribute")!;
            var op = (string)condition.Attribute("operator")!;

            if (!byName.TryGetValue(column, out var attribute))
            {
                throw new PpdsException(
                    ErrorCodes.Validation.InvalidValue,
                    $"The filter for '{entityName}' names the column '{column}', which the table does not have. " +
                    $"Use the column's logical name (ppds metadata attributes {entityName} lists them). {notWritten}");
            }

            if (op is "null" or "not-null")
                continue;

            if (NumberColumns.TryGetValue(attribute.AttributeType, out var number))
            {
                CheckNumber(entityName, column, op, number, ValuesOf(condition), notWritten);
                continue;
            }

            if (!attribute.AttributeType.Equals("DateTime", StringComparison.OrdinalIgnoreCase))
                continue;

            var (behaviour, form, example, pattern) = attribute.DateTimeBehavior switch
            {
                "UserLocal" => ("user local: stored in UTC and shown in each user's time zone",
                    "a UTC date and time, yyyy-MM-ddTHH:mm:ssZ (fractional seconds allowed before the Z)",
                    "'2024-01-02T00:00:00Z'", UtcDateTimePattern),
                "DateOnly" => ("date only: a calendar date without a time zone",
                    "a date, yyyy-MM-dd", "'2024-01-02'", DateOnlyPattern),
                "TimeZoneIndependent" => ("time-zone independent: stored and shown as entered",
                    "a date and time without a zone, yyyy-MM-ddTHH:mm:ss (fractional seconds allowed)",
                    "'2024-01-02T00:00:00'", ZonelessDateTimePattern),
                _ => default((string?, string?, string?, Regex?)),
            };

            if (pattern is null)
            {
                throw new PpdsException(
                    ErrorCodes.Validation.InvalidValue,
                    $"The filter for '{entityName}' compares the date and time column '{column}' with a value, but the " +
                    $"column's date behaviour ('{attribute.DateTimeBehavior ?? "none"}') is not one PPDS knows, so the " +
                    $"meaning of the value cannot be fixed. Test it with IS [NOT] NULL only. {notWritten}");
            }

            if (op is "like" or "not-like")
            {
                throw new PpdsException(
                    ErrorCodes.Validation.InvalidValue,
                    $"The filter for '{entityName}' uses LIKE on the date and time column '{column}' ({behaviour}). " +
                    $"Compare it with {form} instead, for example {column} >= {example}. {notWritten}");
            }

            foreach (var value in ValuesOf(condition))
            {
                var core = pattern == UtcDateTimePattern ? value.TrimEnd('Z') : value;
                if (pattern.IsMatch(value)
                    && DateTime.TryParseExact(core, DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                {
                    continue;
                }

                throw new PpdsException(
                    ErrorCodes.Validation.InvalidValue,
                    $"The filter for '{entityName}' compares the date and time column '{column}' ({behaviour}) with " +
                    $"'{value}', which is not {form}: Dataverse could read it in the time zone or culture of the user who " +
                    $"runs the export. Write {form}, for example {column} >= {example}. {notWritten}");
            }
        }
    }

    /// <summary>A whole number: digits with an optional minus sign, ASCII digits only.</summary>
    private static readonly Regex WholeNumberPattern = new(
        @"^-?[0-9]+\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A number in the invariant form: digits with an optional minus sign and an optional <c>.</c> and digits.</summary>
    private static readonly Regex InvariantNumberPattern = new(
        @"^-?[0-9]+(\.[0-9]+)?\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed record NumberColumn(string Kind, Regex Pattern, string Form, string Example);

    private const string WholeNumberForm =
        "a whole number in digits, with an optional minus sign and no decimal point, space or separator";

    private const string InvariantNumberForm =
        "a number in digits, with an optional minus sign and an optional decimal point written as '.', " +
        "and no space, thousands separator, exponent or currency symbol";

    /// <summary>The number column types (#2029), by the attribute type name the metadata reports.</summary>
    private static readonly Dictionary<string, NumberColumn> NumberColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Integer"] = new("whole number", WholeNumberPattern, WholeNumberForm, "1500"),
        ["BigInt"] = new("big whole number", WholeNumberPattern, WholeNumberForm, "1500"),
        ["Decimal"] = new("decimal", InvariantNumberPattern, InvariantNumberForm, "1500.25"),
        ["Double"] = new("floating point", InvariantNumberPattern, InvariantNumberForm, "1500.25"),
        ["Money"] = new("currency", InvariantNumberPattern, InvariantNumberForm, "1500.25"),
    };

    private static string[] ValuesOf(XElement condition) =>
        condition.Attribute("value") is { } single
            ? new[] { single.Value }
            : condition.Elements("value").Select(v => v.Value).ToArray();

    /// <summary>
    /// A value compared with a number column must be a number whose meaning does not depend on the number format of the
    /// user who runs the export (#2029): ASCII digits with an optional minus sign, and for a decimal, floating-point or
    /// currency column an optional <c>.</c> and digits. A whole-number column takes no decimal point. <c>LIKE</c> is
    /// refused.
    /// </summary>
    private static void CheckNumber(
        string entityName, string column, string op, NumberColumn number, string[] values, string notWritten)
    {
        if (op is "like" or "not-like")
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"The filter for '{entityName}' uses LIKE on the {number.Kind} column '{column}'. Compare it with " +
                $"{number.Form} instead, for example {column} >= {number.Example}. {notWritten}");
        }

        foreach (var value in values)
        {
            if (number.Pattern.IsMatch(value))
                continue;

            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"The filter for '{entityName}' compares the {number.Kind} column '{column}' with '{value}', which is " +
                $"not {number.Form}: Dataverse could read it in the number format of the user who runs the export, or " +
                $"refuse it. Write {number.Form}, for example {column} = {number.Example}. {notWritten}");
        }
    }

    private static BooleanExpression Parse(string entityName, string expression)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        BooleanExpression? condition;
        IList<ParseError> errors;
        using (var reader = new StringReader(expression))
        {
            condition = parser.ParseBooleanExpression(reader, out errors);
        }

        if (errors.Count > 0 || condition is null)
        {
            var detail = errors.Count > 0
                ? $"{errors[0].Message.TrimEnd('.')} (line {errors[0].Line}, column {errors[0].Column})"
                : "it is not one condition";
            throw new PpdsException(
                ErrorCodes.Query.ParseError,
                $"Failed to parse the filter for '{entityName}': {detail}. The filter must be one SQL condition, with nothing after it.");
        }

        // The parser can stop before the end without an error; the conditions after that point would be left out (#1955).
        if (UnreadText.Find(expression, condition.ScriptTokenStream) is { } unread)
        {
            throw new PpdsException(ErrorCodes.Query.ParseError, $"Failed to parse the filter for '{entityName}'. {unread.Message}");
        }

        // The parser drops comments, so text inside one would be ignored without a word.
        var comment = condition.ScriptTokenStream?.FirstOrDefault(t =>
            t.TokenType is TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment);
        if (comment is not null)
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"The filter for '{entityName}' cannot be stored exactly as FetchXML. A comment (-- or /* */) is not supported " +
                $"(line {comment.Line}, column {comment.Column}): its text would be ignored. Remove the comment, or write what it " +
                "holds as part of the condition. Nothing was read or written.");
        }

        return condition;
    }

    private sealed class Translator
    {
        private readonly string _entityName;

        public Translator(string entityName) => _entityName = entityName;

        /// <summary>
        /// Translates <paramref name="expression"/>, or its negation when <paramref name="negate"/> is set, to a
        /// <c>condition</c> or <c>filter</c> element.
        /// </summary>
        public XElement Translate(BooleanExpression expression, bool negate)
        {
            switch (expression)
            {
                case BooleanParenthesisExpression paren:
                    return Translate(paren.Expression, negate);

                case BooleanNotExpression not:
                    return Translate(not.Expression, !negate);

                case BooleanBinaryExpression binary:
                {
                    var isAnd = binary.BinaryExpressionType == BooleanBinaryExpressionType.And;
                    // De Morgan: NOT (a AND b) = NOT a OR NOT b; NOT (a OR b) = NOT a AND NOT b. Both hold in SQL's
                    // three-valued logic, where a row is selected only when the condition is true.
                    var type = isAnd != negate ? "and" : "or";
                    return Group(type,
                        Translate(binary.FirstExpression, negate),
                        Translate(binary.SecondExpression, negate));
                }

                case BooleanComparisonExpression comparison:
                    return TranslateComparison(comparison, negate);

                case BooleanIsNullExpression isNull:
                {
                    var column = Column(isNull.Expression, isNull);
                    var wantsNull = isNull.IsNot == negate;
                    return Condition(column, wantsNull ? "null" : "not-null");
                }

                case InPredicate inPredicate:
                    return TranslateIn(inPredicate, negate);

                case LikePredicate like:
                    return TranslateLike(like, negate);

                case BooleanTernaryExpression ternary
                    when ternary.TernaryExpressionType is BooleanTernaryExpressionType.Between
                        or BooleanTernaryExpressionType.NotBetween:
                {
                    var column = Column(ternary.FirstExpression, ternary);
                    var low = Value(ternary.SecondExpression, ternary);
                    var high = Value(ternary.ThirdExpression, ternary);
                    var isNot = (ternary.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween) != negate;
                    var condition = Condition(column, isNot ? "not-between" : "between",
                        new XElement("value", low), new XElement("value", high));
                    return isNot ? WithNotNull(column, condition) : condition;
                }

                default:
                    throw Refuse(expression, KindOf(expression), "Rewrite it as one of the supported conditions.");
            }
        }

        private XElement TranslateComparison(BooleanComparisonExpression comparison, bool negate)
        {
            if (comparison.FirstExpression is not ColumnReferenceExpression)
            {
                var hint = comparison.SecondExpression is ColumnReferenceExpression && IsLiteral(comparison.FirstExpression)
                    ? "Write the column first (for example statecode = 0, not 0 = statecode)."
                    : "Compare one column of the table with a number or quoted text.";
                throw Refuse(comparison, $"{KindOf(comparison.FirstExpression)} on the left of a comparison", hint);
            }

            var column = Column(comparison.FirstExpression, comparison);

            if (comparison.SecondExpression is NullLiteral)
            {
                throw Refuse(comparison, "A comparison with NULL",
                    "In SQL it never matches a row; write column IS NULL or column IS NOT NULL.");
            }

            if (comparison.SecondExpression is ColumnReferenceExpression
                {
                    MultiPartIdentifier.Identifiers: [{ QuoteType: QuoteType.NotQuoted } word]
                }
                && (word.Value.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || word.Value.Equals("false", StringComparison.OrdinalIgnoreCase)))
            {
                throw Refuse(comparison, $"The word {word.Value} as a value",
                    "SQL has no true or false literal (it is read as a column name); for a yes/no column write 1 or 0.");
            }

            if (comparison.SecondExpression is ColumnReferenceExpression)
            {
                throw Refuse(comparison, "A comparison of a column with another column",
                    "FetchXML stored in a schema can compare a column only with a value.");
            }

            var value = Value(comparison.SecondExpression, comparison);

            var op = comparison.ComparisonType switch
            {
                BooleanComparisonType.Equals => negate ? "ne" : "eq",
                BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation
                    => negate ? "eq" : "ne",
                BooleanComparisonType.LessThan => negate ? "ge" : "lt",
                BooleanComparisonType.LessThanOrEqualTo => negate ? "gt" : "le",
                BooleanComparisonType.GreaterThan => negate ? "le" : "gt",
                BooleanComparisonType.GreaterThanOrEqualTo => negate ? "lt" : "ge",
                _ => throw Refuse(comparison, "The comparison operator", "Use =, <>, !=, <, <=, > or >=."),
            };

            var condition = Condition(column, op, value: value);
            return op == "ne" ? WithNotNull(column, condition) : condition;
        }

        private XElement TranslateIn(InPredicate inPredicate, bool negate)
        {
            var column = Column(inPredicate.Expression, inPredicate);

            if (inPredicate.Subquery is not null)
            {
                throw Refuse(inPredicate, "IN with a subquery",
                    "List the values: column IN (value, value, ...).");
            }

            var values = new List<XElement>();
            foreach (var item in inPredicate.Values)
            {
                if (item is NullLiteral)
                {
                    throw Refuse(inPredicate, "NULL in an IN list",
                        "Leave NULL out of the list and add OR column IS NULL if those rows are wanted.");
                }

                values.Add(new XElement("value", Value(item, inPredicate)));
            }

            var isNot = inPredicate.NotDefined != negate;
            var condition = Condition(column, isNot ? "not-in" : "in", values.ToArray());
            return isNot ? WithNotNull(column, condition) : condition;
        }

        private XElement TranslateLike(LikePredicate like, bool negate)
        {
            var column = Column(like.FirstExpression, like);

            if (like.EscapeExpression is not null)
            {
                throw Refuse(like, "LIKE with ESCAPE",
                    "Use a pattern whose only wildcards are % and _, without ESCAPE.");
            }

            if (like.SecondExpression is not StringLiteral pattern)
            {
                throw Refuse(like, "A LIKE pattern that is not quoted text", "Write the pattern as quoted text.");
            }

            if (pattern.Value.Contains('[') || pattern.Value.Contains(']'))
            {
                throw Refuse(like, "A LIKE pattern with [ or ]",
                    "Use a pattern whose only wildcards are % and _; character ranges and bracket escapes are not supported.");
            }

            RefuseCollation(pattern, like);
            CheckText(pattern.Value, like);

            var isNot = like.NotDefined != negate;
            var condition = Condition(column, isNot ? "not-like" : "like", value: pattern.Value);
            return isNot ? WithNotNull(column, condition) : condition;
        }

        private string Column(ScalarExpression expression, TSqlFragment owner)
        {
            if (expression is not ColumnReferenceExpression columnRef)
            {
                throw Refuse(owner, $"{KindOf(expression)} in place of a column",
                    "Put a column of the table on the left of the condition.");
            }

            RefuseCollation(columnRef, owner);

            var parts = columnRef.MultiPartIdentifier?.Identifiers;
            if (columnRef.ColumnType != ColumnType.Regular || parts is null || parts.Count != 1)
            {
                throw Refuse(owner, "A qualified or special column name",
                    "Name the column by its logical name alone (for example name, not account.name).");
            }

            var name = parts[0].Value.ToLowerInvariant();
            if (!EntityNamePattern.IsMatch(name))
            {
                throw Refuse(owner, "A column name that is not a logical name",
                    "Column logical names match [a-z_][a-z0-9_]*.");
            }

            return name;
        }

        private void RefuseCollation(ScalarExpression expression, TSqlFragment owner)
        {
            if (expression is PrimaryExpression { Collation: not null })
            {
                throw Refuse(owner, "COLLATE",
                    "FetchXML compares with the column's own collation; remove COLLATE.");
            }
        }

        private static bool IsLiteral(ScalarExpression expression) =>
            expression is IntegerLiteral or NumericLiteral or StringLiteral
            || expression is UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral or NumericLiteral };

        private string Value(ScalarExpression expression, TSqlFragment owner)
        {
            RefuseCollation(expression, owner);

            switch (expression)
            {
                case IntegerLiteral integer:
                    return integer.Value;

                case NumericLiteral numeric:
                    return numeric.Value;

                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral or NumericLiteral } negative:
                    return "-" + ((Microsoft.SqlServer.TransactSql.ScriptDom.Literal)negative.Expression).Value;

                case StringLiteral text:
                    CheckText(text.Value, owner);
                    return text.Value;

                case NullLiteral:
                    throw Refuse(owner, "NULL as a value", "Test for NULL with IS NULL or IS NOT NULL.");

                case RealLiteral:
                case MoneyLiteral:
                case BinaryLiteral:
                    throw Refuse(owner, $"A {KindOf(expression)}",
                        "Write a number as digits with an optional decimal point (for example 1500 or 12.5), or text in quotes.");

                default:
                    throw Refuse(owner, $"{KindOf(expression)} as a value",
                        "Compare the column with a number or quoted text.");
            }
        }

        private void CheckText(string value, TSqlFragment owner)
        {
            if (value.Length == 0)
            {
                throw Refuse(owner, "Empty text",
                    "Dataverse does not store empty text; test for a missing value with IS NULL.");
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                throw Refuse(owner, "Text of spaces only",
                    "How Dataverse compares it is not known; test for a missing value with IS NULL.");
            }

            if (value.Any(char.IsControl))
            {
                throw Refuse(owner, "Text with a control character (such as a tab or line break)",
                    "Remove the control character from the value.");
            }

            for (var i = 0; i < value.Length; i++)
            {
                if (XmlConvert.IsXmlChar(value[i]))
                    continue;
                if (i + 1 < value.Length && XmlConvert.IsXmlSurrogatePair(value[i + 1], value[i]))
                {
                    i++;
                    continue;
                }

                throw Refuse(owner, "Text with a character that XML cannot carry (such as U+FFFE or a lone surrogate)",
                    "Remove that character from the value.");
            }
        }


        private static XElement Condition(string column, string op, params XElement[] values) =>
            new("condition", new XAttribute("attribute", column), new XAttribute("operator", op), values);

        private static XElement Condition(string column, string op, string value) =>
            new("condition",
                new XAttribute("attribute", column),
                new XAttribute("operator", op),
                new XAttribute("value", value));

        /// <summary>
        /// FetchXML's <c>ne</c> and <c>not-*</c> operators also match rows whose column is NULL; SQL's never do.
        /// </summary>
        private static XElement WithNotNull(string column, XElement condition) =>
            Group("and", condition, Condition(column, "not-null"));

        /// <summary>Builds a filter of <paramref name="type"/>, merging child filters of the same type.</summary>
        private static XElement Group(string type, params XElement[] parts)
        {
            // A chain of ANDs or ORs has all its earlier conditions in the first part: they stay where they are, so a
            // long chain is not copied once per condition.
            var first = parts[0];
            var filter = first.Name == "filter" && (string?)first.Attribute("type") == type
                ? first
                : new XElement("filter", new XAttribute("type", type), first);
            foreach (var part in parts.Skip(1))
            {
                if (part.Name == "filter" && (string?)part.Attribute("type") == type)
                    filter.Add(part.Elements());
                else
                    filter.Add(part);
            }

            return filter;
        }

        private PpdsException Refuse(TSqlFragment fragment, string what, string instead)
        {
            var stream = fragment.ScriptTokenStream;
            if (stream is null || fragment.FirstTokenIndex < 0 || fragment.LastTokenIndex < fragment.FirstTokenIndex)
            {
                return new PpdsException(
                    ErrorCodes.Validation.InvalidValue,
                    $"The filter for '{_entityName}' cannot be stored exactly as FetchXML. {what} is not supported. " +
                    $"{instead} Nothing was read or written. {Supported}");
            }

            var first = FirstTokenIndex(fragment, stream);
            var text = string.Concat(stream
                .Skip(first)
                .Take(fragment.LastTokenIndex - first + 1)
                .Select(t => t.Text)).Trim();
            return new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"The filter for '{_entityName}' cannot be stored exactly as FetchXML. {what} is not supported, in: {text} " +
                $"(line {stream[first].Line}, column {stream[first].Column}). {instead} Nothing was read or written. {Supported}");
        }

        /// <summary>
        /// The parser starts an EXISTS predicate at its subquery; the refusal quotes it from the EXISTS keyword.
        /// </summary>
        private static int FirstTokenIndex(TSqlFragment fragment, IList<TSqlParserToken> stream)
        {
            var first = fragment.FirstTokenIndex;
            if (fragment is not ExistsPredicate)
                return first;

            for (var i = first - 1; i >= 0; i--)
            {
                if (stream[i].TokenType == TSqlTokenType.WhiteSpace)
                    continue;
                return stream[i].TokenType == TSqlTokenType.Exists ? i : first;
            }

            return first;
        }

        private static string KindOf(TSqlFragment fragment) => fragment switch
        {
            FunctionCall => "A function call",
            BinaryExpression => "Arithmetic or text concatenation",
            UnaryExpression => "A signed or negated expression",
            VariableReference or GlobalVariableExpression => "A variable",
            SearchedCaseExpression or SimpleCaseExpression => "CASE",
            CastCall or ConvertCall or TryCastCall or TryConvertCall => "CAST or CONVERT",
            ScalarSubquery => "A subquery",
            ExistsPredicate => "EXISTS",
            FullTextPredicate => "A full-text predicate (CONTAINS or FREETEXT)",
            ParenthesisExpression => "A parenthesised value",
            ColumnReferenceExpression => "A column",
            RealLiteral => "floating-point number (such as 1e5)",
            MoneyLiteral => "money literal (such as $5)",
            BinaryLiteral => "binary literal (such as 0x01)",
            OdbcLiteral => "An ODBC literal",
            DefaultLiteral => "DEFAULT",
            Microsoft.SqlServer.TransactSql.ScriptDom.Literal => "This literal",
            BooleanTernaryExpression => "This three-part condition",
            _ => $"This kind of condition ({fragment.GetType().Name})",
        };
    }
}
