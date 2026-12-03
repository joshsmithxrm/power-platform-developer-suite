using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PPDS.Cli.Infrastructure.Errors;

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
/// </remarks>
public static class FilterTranspiler
{
    private static readonly Regex EntityNamePattern = new(@"^[a-z_][a-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>A text value that starts like a date (2024-01-02, 01/02/2024, 2.1.2024).</summary>
    private static readonly Regex DateLikePattern = new(
        @"^\s*(\d{4}-\d{1,2}-\d{1,2}|\d{1,2}[/.-]\d{1,2}[/.-]\d{2,4})", RegexOptions.Compiled);

    /// <summary>The one date form admitted: a UTC date and time.</summary>
    private static readonly Regex UtcDateTimePattern = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?Z$", RegexOptions.Compiled);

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

        var condition = Parse(entityName, expression);
        var translated = new Translator(entityName).Translate(condition, negate: false);

        var root = translated.Name == "filter"
            ? translated
            : new XElement("filter", new XAttribute("type", "and"), translated);

        return root.ToString(SaveOptions.DisableFormatting);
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
                    CheckDate(text.Value, owner);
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

            if (value.Any(char.IsControl))
            {
                throw Refuse(owner, "Text with a control character (such as a tab or line break)",
                    "Remove the control character from the value.");
            }
        }

        private void CheckDate(string value, TSqlFragment owner)
        {
            if (!DateLikePattern.IsMatch(value))
                return;

            if (UtcDateTimePattern.IsMatch(value)
                && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out _))
            {
                return;
            }

            throw Refuse(owner, "A date that is not a UTC date and time",
                "Dataverse reads a date without a time zone in the time zone of the user who runs the export. " +
                "Write it in UTC as yyyy-MM-ddTHH:mm:ssZ (for example '2024-01-02T00:00:00Z').");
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
            var filter = new XElement("filter", new XAttribute("type", type));
            foreach (var part in parts)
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
            var text = TextOf(fragment);
            return new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"The filter for '{_entityName}' cannot be stored exactly as FetchXML. {what} is not supported, in: {text} " +
                $"(line {fragment.StartLine}, column {fragment.StartColumn}). {instead} Nothing was read or written. {Supported}");
        }

        private static string TextOf(TSqlFragment fragment)
        {
            if (fragment.ScriptTokenStream is null || fragment.FirstTokenIndex < 0 || fragment.LastTokenIndex < fragment.FirstTokenIndex)
                return fragment.GetType().Name;

            var tokens = fragment.ScriptTokenStream
                .Skip(fragment.FirstTokenIndex)
                .Take(fragment.LastTokenIndex - fragment.FirstTokenIndex + 1)
                .Select(t => t.Text);
            return string.Concat(tokens).Trim();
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
