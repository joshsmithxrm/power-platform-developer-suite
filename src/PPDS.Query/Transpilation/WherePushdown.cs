using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace PPDS.Query.Transpilation;

/// <summary>
/// Decides which parts of a WHERE clause are sent to Dataverse as a FetchXML filter and which are evaluated client-side,
/// and removes <c>NOT</c> from a WHERE clause without changing which rows it selects. Shared by
/// <see cref="FetchXmlGenerator"/> (what is sent) and the plan builder (what is filtered client-side), so the two always
/// agree.
/// </summary>
/// <remarks>
/// <para>
/// FetchXML has no <c>NOT</c>, and its negated operators (<c>ne</c>, <c>not-in</c>, <c>not-like</c>, ...) are true for a
/// NULL column, where T-SQL's three-valued logic makes <c>NOT (column = value)</c> unknown. <see cref="PushNotInward"/>
/// rewrites every <c>NOT</c> into an equivalent NOT-free condition by De Morgan's laws, guarding a negated operator with
/// <c>IS NOT NULL</c> where the operator would otherwise match NULL, so the result selects exactly the rows the T-SQL
/// statement selects (<c>NOT (a = 5)</c> becomes <c>a &lt;&gt; 5 AND a IS NOT NULL</c>).
/// </para>
/// <para>
/// A condition that cannot be sent (a comparison that is not column against value) is evaluated client-side. Inside an
/// <c>OR</c>, leaving one disjunct out of the server filter would narrow the OR and lose rows, so an OR that holds such a
/// condition is not sent at all and is evaluated client-side as a whole (<see cref="ExtractClientSideFilter"/>).
/// </para>
/// </remarks>
internal static class WherePushdown
{
    /// <summary>
    /// Returns a condition equivalent to <paramref name="condition"/> under T-SQL three-valued logic in which every
    /// <c>NOT</c> has been pushed into the leaves and removed. A subtree without <c>NOT</c> is returned as the same
    /// instance. A <c>NOT</c> is left in place, with its subtree unchanged, when it is kept as it was sent before
    /// (<see cref="KeepsPreviousForm"/>) or covers a predicate that cannot be negated exactly here (for example
    /// <c>NOT EXISTS</c>).
    /// </summary>
    /// <param name="condition">The WHERE condition.</param>
    /// <param name="noClientFilter">
    /// True when no client-side filter evaluates the WHERE clause over the rows read: a caller that runs the FetchXML
    /// as it is, or a query that Dataverse aggregates (<see cref="IsAggregated"/>). A <c>NOT</c> over any condition that
    /// cannot be sent exactly is then kept as it was sent before, so such a query never matches a row it did not match
    /// before because of a negated condition nobody evaluates.
    /// </param>
    public static BooleanExpression PushNotInward(BooleanExpression condition, bool noClientFilter = false)
    {
        if (noClientFilter && IsWholeWhereAsBefore(condition))
            return condition;

        return PushNotInwardCore(condition, noClientFilter);
    }

    /// <summary>
    /// True when a WHERE clause run without a client-side filter is generated exactly as before the NOT rewrite: some
    /// condition in it, anywhere, cannot be sent exactly (it is dropped or narrowed). Pushing a NOT down beside such a
    /// condition could select rows that neither the previous form nor T-SQL selects (for example
    /// <c>NOT (a = 1) AND b = c</c>, where <c>b = c</c> is dropped). Only a WHERE clause that is sent exactly as a whole
    /// gets the NOT rewrite.
    /// </summary>
    public static bool IsWholeWhereAsBefore(BooleanExpression where) => !IsSentExactly(where);

    /// <summary>
    /// True when the statement's WHERE clause is generated and filtered exactly as before the NOT rewrite, whatever the
    /// caller: the FROM clause joins another table (every WHERE condition is written on the root entity, #1614, so a
    /// negated condition on a joined column would select other rows), or no client-side filter evaluates the rows read
    /// and some condition cannot be sent exactly (<see cref="IsWholeWhereAsBefore"/>).
    /// </summary>
    public static bool KeepsWhereAsBefore(QuerySpecification querySpec, bool noClientFilter)
        => querySpec.WhereClause?.SearchCondition is { } where
           && (t_keepAsBeforeDepth > 0
               || HasJoin(querySpec)
               || HasSubqueryOrForeignColumn(querySpec, where)
               || (noClientFilter && IsWholeWhereAsBefore(where))
               || (ContainsNot(where) && IsWholeWhereAsBefore(where)));

    /// <summary>True when the condition holds a NOT anywhere (the only case the NOT rewrite changes).</summary>
    private static bool ContainsNot(BooleanExpression where)
    {
        var finder = new NotFinder();
        where.Accept(finder);
        return finder.Found;
    }

    private sealed class NotFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(BooleanNotExpression node) => Found = true;
    }

    [ThreadStatic]
    private static int t_keepAsBeforeDepth;

    /// <summary>
    /// While the returned scope is open on this thread, every WHERE clause is generated and filtered as before. The plan
    /// builder opens it for every query specification that is not the statement's own top-level SELECT, UPDATE or
    /// DELETE (a subquery, CTE, set operation, or the outer part of an IN/EXISTS plan).
    /// </summary>
    public static KeepAsBefore KeepAsBeforeScope()
    {
        t_keepAsBeforeDepth++;
        return new KeepAsBefore(true);
    }

    /// <summary>Closes a <see cref="KeepAsBeforeScope"/>; the default value does nothing.</summary>
    public readonly struct KeepAsBefore(bool open) : IDisposable
    {
        public void Dispose()
        {
            if (open) t_keepAsBeforeDepth--;
        }
    }

    /// <summary>
    /// True when the WHERE clause holds a subquery (IN, EXISTS or scalar), or a column qualified by anything but the FROM
    /// root's own name or alias (an outer reference is written on the root entity, #1614).
    /// </summary>
    private static bool HasSubqueryOrForeignColumn(QuerySpecification querySpec, BooleanExpression where)
    {
        string? rootName = null, rootAlias = null;
        if (querySpec.FromClause?.TableReferences is { Count: 1 } refs && refs[0] is NamedTableReference named)
        {
            rootName = named.SchemaObject?.BaseIdentifier?.Value;
            rootAlias = named.Alias?.Value;
        }

        var finder = new SubqueryOrForeignColumnFinder(rootName, rootAlias);
        where.Accept(finder);
        return finder.Found;
    }

    private sealed class SubqueryOrForeignColumnFinder(string? rootName, string? rootAlias) : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(ScalarSubquery node) => Found = true;

        public override void Visit(ExistsPredicate node) => Found = true;

        public override void Visit(InPredicate node)
        {
            if (node.Subquery is not null) Found = true;
        }

        public override void Visit(ColumnReferenceExpression node)
        {
            var parts = node.MultiPartIdentifier?.Identifiers;
            if (parts is null || parts.Count < 2) return;
            var qualifier = parts[parts.Count - 2].Value;
            if (!string.Equals(qualifier, rootName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(qualifier, rootAlias, StringComparison.OrdinalIgnoreCase))
                Found = true;
        }
    }

    /// <summary>True when the FROM clause is anything but one table.</summary>
    public static bool HasJoin(QuerySpecification querySpec)
        => querySpec.FromClause is { } from
           && !(from.TableReferences.Count == 1 && from.TableReferences[0] is NamedTableReference);

    private static BooleanExpression PushNotInwardCore(BooleanExpression condition, bool noClientFilter)
    {
        // An OR that holds a NOT kept as before is kept as before as a whole: it is sent and filtered as before, so its
        // server filter is never narrower than before.
        if (condition is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or
            && ContainsKeptNot(or, noClientFilter))
            return condition;

        switch (condition)
        {
            case BooleanNotExpression not:
                return KeepsPreviousForm(not, noClientFilter) ? not : Negate(not.Expression, noClientFilter) ?? not;

            case BooleanParenthesisExpression paren:
            {
                var inner = PushNotInwardCore(paren.Expression, noClientFilter);
                return ReferenceEquals(inner, paren.Expression) ? paren : Paren(inner);
            }

            case BooleanBinaryExpression binary:
            {
                var first = PushNotInwardCore(binary.FirstExpression, noClientFilter);
                var second = PushNotInwardCore(binary.SecondExpression, noClientFilter);
                return ReferenceEquals(first, binary.FirstExpression) && ReferenceEquals(second, binary.SecondExpression)
                    ? binary
                    : Binary(binary.BinaryExpressionType, first, second);
            }

            default:
                return condition;
        }
    }

    /// <summary>
    /// Returns a NOT-free condition that is true exactly where <paramref name="condition"/> is false (not where it is
    /// unknown), or null when the leaf cannot be negated here and must stay under a <c>NOT</c>.
    /// </summary>
    private static BooleanExpression? Negate(BooleanExpression condition, bool noClientFilter)
    {
        switch (condition)
        {
            case BooleanParenthesisExpression paren:
                return Negate(paren.Expression, noClientFilter) is { } negatedInner ? Paren(negatedInner) : null;

            case BooleanNotExpression not:
                // NOT (NOT x) is true exactly where x is true.
                return PushNotInwardCore(not.Expression, noClientFilter);

            case BooleanBinaryExpression binary:
            {
                // De Morgan: under three-valued logic, (a AND b) is false exactly where a is false or b is false,
                // and (a OR b) is false exactly where both are false.
                var first = Negate(binary.FirstExpression, noClientFilter) ?? Residual(binary.FirstExpression, noClientFilter);
                var second = Negate(binary.SecondExpression, noClientFilter) ?? Residual(binary.SecondExpression, noClientFilter);
                var type = binary.BinaryExpressionType == BooleanBinaryExpressionType.And
                    ? BooleanBinaryExpressionType.Or
                    : BooleanBinaryExpressionType.And;
                return Paren(Binary(type, first, second));
            }

            case BooleanComparisonExpression comparison:
                return NegateComparison(comparison);

            case BooleanIsNullExpression isNull:
                // IS NULL is never unknown.
                return new BooleanIsNullExpression { Expression = isNull.Expression, IsNot = !isNull.IsNot };

            case InPredicate { Subquery: null } inPredicate:
                return NegateIn(inPredicate);

            case LikePredicate like:
                return NegateLike(like);

            case BooleanTernaryExpression ternary:
                return NegateBetween(ternary);

            default:
                return null;
        }
    }

    private static BooleanExpression? NegateComparison(BooleanComparisonExpression comparison)
    {
        var left = comparison.FirstExpression;
        var right = comparison.SecondExpression;

        // A comparison with NULL is unknown, so it is never false.
        if (left is NullLiteral || right is NullLiteral)
            return Never(left, right);

        BooleanComparisonType negated;
        switch (comparison.ComparisonType)
        {
            case BooleanComparisonType.Equals:
                negated = BooleanComparisonType.NotEqualToBrackets;
                break;
            case BooleanComparisonType.NotEqualToBrackets:
            case BooleanComparisonType.NotEqualToExclamation:
                negated = BooleanComparisonType.Equals;
                break;
            case BooleanComparisonType.LessThan:
                negated = BooleanComparisonType.GreaterThanOrEqualTo;
                break;
            case BooleanComparisonType.GreaterThan:
                negated = BooleanComparisonType.LessThanOrEqualTo;
                break;
            case BooleanComparisonType.LessThanOrEqualTo:
                negated = BooleanComparisonType.GreaterThan;
                break;
            case BooleanComparisonType.GreaterThanOrEqualTo:
                negated = BooleanComparisonType.LessThan;
                break;
            case BooleanComparisonType.NotLessThan: // !< is >=
                negated = BooleanComparisonType.LessThan;
                break;
            case BooleanComparisonType.NotGreaterThan: // !> is <=
                negated = BooleanComparisonType.GreaterThan;
                break;
            default:
                return null;
        }

        BooleanExpression result = new BooleanComparisonExpression
        {
            ComparisonType = negated,
            FirstExpression = left,
            SecondExpression = right
        };

        // FetchXML's ne is true for a NULL column; T-SQL's <> is unknown there. The other operators never match NULL,
        // and a comparison evaluated client-side is false when either side is NULL.
        if (negated == BooleanComparisonType.NotEqualToBrackets)
            result = GuardNotNull(result, left, right);

        return result;
    }

    private static BooleanExpression NegateIn(InPredicate inPredicate)
    {
        var values = inPredicate.Values;
        var nonNull = values.Where(v => v is not NullLiteral).ToList();

        if (!inPredicate.NotDefined)
        {
            // x IN (..., NULL, ...) is true or unknown, never false.
            if (nonNull.Count != values.Count)
                return Never(inPredicate.Expression);

            var notIn = new InPredicate { Expression = inPredicate.Expression, NotDefined = true };
            foreach (var v in values) notIn.Values.Add(v);
            // FetchXML's not-in is true for a NULL column.
            return GuardNotNull(notIn, inPredicate.Expression);
        }

        // NOT (x NOT IN (list)) is true exactly where x equals a non-NULL value of the list.
        if (nonNull.Count == 0)
            return Never(inPredicate.Expression);

        var inList = new InPredicate { Expression = inPredicate.Expression, NotDefined = false };
        foreach (var v in nonNull) inList.Values.Add(v);
        return inList;
    }

    private static BooleanExpression NegateLike(LikePredicate like)
    {
        if (like.FirstExpression is NullLiteral || like.SecondExpression is NullLiteral)
            return Never(like.FirstExpression, like.SecondExpression);

        BooleanExpression negated = new LikePredicate
        {
            FirstExpression = like.FirstExpression,
            SecondExpression = like.SecondExpression,
            EscapeExpression = like.EscapeExpression,
            OdbcEscape = like.OdbcEscape,
            NotDefined = !like.NotDefined
        };

        // FetchXML's not-like (and not-begin-with, not-end-with) is true for a NULL column.
        return like.NotDefined ? negated : GuardNotNull(negated, like.FirstExpression, like.SecondExpression);
    }

    private static BooleanExpression NegateBetween(BooleanTernaryExpression ternary)
    {
        // NOT (x NOT BETWEEN a AND b) is x BETWEEN a AND b.
        if (ternary.TernaryExpressionType == BooleanTernaryExpressionType.NotBetween)
        {
            return new BooleanTernaryExpression
            {
                TernaryExpressionType = BooleanTernaryExpressionType.Between,
                FirstExpression = ternary.FirstExpression,
                SecondExpression = ternary.SecondExpression,
                ThirdExpression = ternary.ThirdExpression
            };
        }

        // x BETWEEN a AND b is x >= a AND x <= b; its negation is x < a OR x > b (each false where a side is NULL).
        var low = NegateComparison(new BooleanComparisonExpression
        {
            ComparisonType = BooleanComparisonType.GreaterThanOrEqualTo,
            FirstExpression = ternary.FirstExpression,
            SecondExpression = ternary.SecondExpression
        })!;
        var high = NegateComparison(new BooleanComparisonExpression
        {
            ComparisonType = BooleanComparisonType.LessThanOrEqualTo,
            FirstExpression = ternary.FirstExpression,
            SecondExpression = ternary.ThirdExpression
        })!;
        return Paren(Binary(BooleanBinaryExpressionType.Or, low, high));
    }

    /// <summary>
    /// A condition that is never true. Over a column it is <c>c IS NULL AND c IS NOT NULL</c>, which is sent to Dataverse;
    /// otherwise <c>1 = 0</c>, which is evaluated client-side.
    /// </summary>
    private static BooleanExpression Never(params ScalarExpression[] operands)
    {
        if (operands.OfType<ColumnReferenceExpression>().FirstOrDefault() is { } column)
        {
            return Paren(Binary(
                BooleanBinaryExpressionType.And,
                new BooleanIsNullExpression { Expression = column, IsNot = false },
                new BooleanIsNullExpression { Expression = column, IsNot = true }));
        }

        return new BooleanComparisonExpression
        {
            ComparisonType = BooleanComparisonType.Equals,
            FirstExpression = new IntegerLiteral { Value = "1" },
            SecondExpression = new IntegerLiteral { Value = "0" }
        };
    }

    /// <summary>Adds <c>c IS NOT NULL</c> for each operand that is a column.</summary>
    private static BooleanExpression GuardNotNull(BooleanExpression condition, params ScalarExpression[] operands)
    {
        var result = condition;
        foreach (var column in operands.OfType<ColumnReferenceExpression>())
        {
            result = Binary(
                BooleanBinaryExpressionType.And,
                result,
                new BooleanIsNullExpression { Expression = column, IsNot = true });
        }

        return ReferenceEquals(result, condition) ? condition : Paren(result);
    }

    private static BooleanNotExpression Residual(BooleanExpression leaf, bool noClientFilter)
        => new() { Expression = PushNotInwardCore(leaf, noClientFilter) };

    private static BooleanParenthesisExpression Paren(BooleanExpression inner)
        => inner as BooleanParenthesisExpression ?? new BooleanParenthesisExpression { Expression = inner };

    private static BooleanBinaryExpression Binary(
        BooleanBinaryExpressionType type, BooleanExpression first, BooleanExpression second)
        => new() { BinaryExpressionType = type, FirstExpression = first, SecondExpression = second };

    // ───────────── NOTs kept as they were sent before ─────────────

    /// <summary>
    /// True when this <c>NOT</c> is kept, with its whole subtree, as it was sent before this rewrite existed (the
    /// generator then sends its inner condition the old way, and the client filter treats it the old way): pushing it
    /// down could select rows the previous form did not, because a condition under it is not sent exactly.
    /// <list type="bullet">
    /// <item>Always: the subtree holds a variable (sent as its name, #1618) or a literal the generator does not write
    /// as a value (sent as an empty value).</item>
    /// <item>Always: the subtree holds a <c>LIKE</c>, <c>IN</c>, <c>IS NULL</c> or <c>NOT BETWEEN</c> whose negation would
    /// still be left out of the filter (#1612: an expression or column where a column or a literal is needed).</item>
    /// <item>With <paramref name="noClientFilter"/>: the subtree holds any condition that cannot be sent exactly
    /// (a comparison that is not column against literal, <c>BETWEEN</c> on an expression, <c>LIKE ... ESCAPE</c>, or a
    /// comparison this rewrite cannot negate). Such a caller has no client filter to evaluate it.</item>
    /// </list>
    /// </summary>
    public static bool KeepsPreviousForm(BooleanNotExpression not, bool noClientFilter)
    {
        var inner = not.Expression;
        if (HasVariableOrUnwrittenLiteral(inner) || HasLeafLeftOutAfterNegation(inner))
            return true;
        return noClientFilter && !IsSentExactly(inner);
    }

    /// <summary>True when the condition holds a <c>NOT</c> kept as it was sent before.</summary>
    public static bool ContainsKeptNot(BooleanExpression expr, bool noClientFilter) => expr switch
    {
        BooleanNotExpression not => KeepsPreviousForm(not, noClientFilter),
        BooleanBinaryExpression bin => ContainsKeptNot(bin.FirstExpression, noClientFilter) || ContainsKeptNot(bin.SecondExpression, noClientFilter),
        BooleanParenthesisExpression paren => ContainsKeptNot(paren.Expression, noClientFilter),
        _ => false
    };

    /// <summary>
    /// True when Dataverse aggregates the query's rows (an aggregate function in the SELECT list, or GROUP BY): no
    /// client-side filter can then evaluate a WHERE condition over the rows read, so the WHERE clause is sent as for a
    /// caller without one (see <see cref="PushNotInward"/>).
    /// </summary>
    public static bool IsAggregated(QuerySpecification querySpec)
    {
        foreach (var element in querySpec.SelectElements)
        {
            if (element is SelectScalarExpression { Expression: FunctionCall func }
                && func.FunctionName?.Value is { } name
                && AggregateFunctionNames.Contains(name))
            {
                return true;
            }
        }
        return querySpec.GroupByClause?.GroupingSpecifications.Count > 0;
    }

    private static readonly HashSet<string> AggregateFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX", "COUNT_BIG", "STDEV", "STDEVP", "VAR", "VARP"
    };

    private static bool HasVariableOrUnwrittenLiteral(BooleanExpression condition)
    {
        var finder = new VariableOrUnwrittenLiteralFinder();
        condition.Accept(finder);
        return finder.Found;
    }

    private sealed class VariableOrUnwrittenLiteralFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(VariableReference node) => Found = true;

        public override void Visit(GlobalVariableExpression node) => Found = true;

        public override void Visit(Literal node)
        {
            if (!IsWrittenLiteral(node)) Found = true;
        }
    }

    /// <summary>The literal kinds the FetchXML generator writes as a value; any other is sent as an empty value.</summary>
    private static bool IsWrittenLiteral(ScalarExpression expression) => expression switch
    {
        StringLiteral or IntegerLiteral or NumericLiteral or RealLiteral or NullLiteral => true,
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral or NumericLiteral or RealLiteral } => true,
        _ => false
    };

    private static bool HasLeafLeftOutAfterNegation(BooleanExpression condition) => condition switch
    {
        BooleanParenthesisExpression paren => HasLeafLeftOutAfterNegation(paren.Expression),
        BooleanNotExpression not => HasLeafLeftOutAfterNegation(not.Expression),
        BooleanBinaryExpression bin => HasLeafLeftOutAfterNegation(bin.FirstExpression) || HasLeafLeftOutAfterNegation(bin.SecondExpression),
        // ESCAPE is not sent (the generator ignores it), so the negated LIKE would match other rows.
        LikePredicate like => !(like.FirstExpression is ColumnReferenceExpression && like.SecondExpression is StringLiteral or NullLiteral)
            || like.EscapeExpression is not null || like.OdbcEscape,
        BooleanIsNullExpression isNull => isNull.Expression is not ColumnReferenceExpression,
        InPredicate { Subquery: null } inPredicate => inPredicate.Expression is not ColumnReferenceExpression || !inPredicate.Values.All(IsWrittenLiteral),
        BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.NotBetween } ternary =>
            ternary.FirstExpression is not ColumnReferenceExpression || !IsWrittenLiteral(ternary.SecondExpression) || !IsWrittenLiteral(ternary.ThirdExpression),
        _ => false
    };

    /// <summary>True when every condition in the tree is sent to Dataverse exactly, before and after negation.</summary>
    private static bool IsSentExactly(BooleanExpression condition) => condition switch
    {
        BooleanParenthesisExpression paren => IsSentExactly(paren.Expression),
        BooleanNotExpression not => IsSentExactly(not.Expression),
        BooleanBinaryExpression bin => IsSentExactly(bin.FirstExpression) && IsSentExactly(bin.SecondExpression),
        BooleanComparisonExpression comparison => IsNegatable(comparison.ComparisonType)
            && ((comparison.FirstExpression is ColumnReferenceExpression && IsWrittenLiteral(comparison.SecondExpression))
                || (comparison.SecondExpression is ColumnReferenceExpression && IsWrittenLiteral(comparison.FirstExpression))),
        BooleanIsNullExpression isNull => isNull.Expression is ColumnReferenceExpression,
        InPredicate { Subquery: null } inPredicate => inPredicate.Expression is ColumnReferenceExpression && inPredicate.Values.All(IsWrittenLiteral),
        LikePredicate like => like.FirstExpression is ColumnReferenceExpression && like.SecondExpression is StringLiteral or NullLiteral
            && like.EscapeExpression is null && !like.OdbcEscape,
        BooleanTernaryExpression ternary => ternary.FirstExpression is ColumnReferenceExpression
            && IsWrittenLiteral(ternary.SecondExpression) && IsWrittenLiteral(ternary.ThirdExpression),
        _ => false
    };

    private static bool IsNegatable(BooleanComparisonType type) => type is BooleanComparisonType.Equals
        or BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation
        or BooleanComparisonType.LessThan or BooleanComparisonType.GreaterThan
        or BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.GreaterThanOrEqualTo
        or BooleanComparisonType.NotLessThan or BooleanComparisonType.NotGreaterThan;

    // ───────────── What is evaluated client-side ─────────────

    /// <summary>
    /// Returns the part of a WHERE clause (already passed through <see cref="PushNotInward"/>) that must be evaluated
    /// client-side, or null when everything is sent to Dataverse. Under AND only the conjuncts that need the client are
    /// returned; an OR that holds any such condition is returned whole, because it is not sent at all. A <c>NOT</c> kept
    /// as it was sent before, and an OR that holds one, are treated as before: returned when they hold a comparison
    /// that cannot be sent.
    /// </summary>
    /// <param name="where">The WHERE condition after <see cref="PushNotInward"/>.</param>
    /// <param name="noClientFilter">The value passed to <see cref="PushNotInward"/>.</param>
    public static BooleanExpression? ExtractClientSideFilter(BooleanExpression? where, bool noClientFilter = false)
    {
        if (where is null) return null;

        if (IsExpressionComparison(where)) return where;

        if (where is BooleanNotExpression not)
            return (!noClientFilter && !KeepsPreviousForm(not, noClientFilter: false)) || ContainsExpressionComparison(not.Expression)
                ? where
                : null;

        if (where is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } andExpr)
        {
            var leftClient = ExtractClientSideFilter(andExpr.FirstExpression, noClientFilter);
            var rightClient = ExtractClientSideFilter(andExpr.SecondExpression, noClientFilter);

            if (leftClient != null && rightClient != null)
            {
                // Both sides have client conditions — keep the AND
                return where;
            }
            return leftClient ?? rightClient;
        }

        if (where is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } orExpr)
        {
            var client = noClientFilter || ContainsKeptNot(orExpr, noClientFilter)
                ? ContainsExpressionComparison(orExpr)
                : ContainsClientSideCondition(orExpr);
            return client ? where : null;
        }

        if (where is BooleanParenthesisExpression parenExpr)
        {
            return ExtractClientSideFilter(parenExpr.Expression, noClientFilter);
        }

        return null;
    }

    /// <summary>
    /// True for an OR the generator does not send when a client-side filter evaluates it: it holds a condition that
    /// must be evaluated client-side and no <c>NOT</c> kept as it was sent before (such an OR is sent as before).
    /// Without a client-side filter every OR is sent as before.
    /// </summary>
    public static bool IsUnsentOr(BooleanBinaryExpression binary)
        => binary.BinaryExpressionType == BooleanBinaryExpressionType.Or
           && !ContainsKeptNot(binary, noClientFilter: false)
           && ContainsClientSideCondition(binary);

    /// <summary>
    /// True when the condition holds a comparison that cannot be sent to Dataverse or a <c>NOT</c> left in place by
    /// <see cref="PushNotInward"/> that is evaluated client-side.
    /// </summary>
    public static bool ContainsClientSideCondition(BooleanExpression expr)
    {
        return expr switch
        {
            BooleanComparisonExpression => IsExpressionComparison(expr),
            BooleanBinaryExpression bin => ContainsClientSideCondition(bin.FirstExpression)
                                          || ContainsClientSideCondition(bin.SecondExpression),
            BooleanParenthesisExpression paren => ContainsClientSideCondition(paren.Expression),
            BooleanNotExpression not => !KeepsPreviousForm(not, noClientFilter: false) || ContainsExpressionComparison(not.Expression),
            _ => false
        };
    }

    /// <summary>
    /// The previous rule for what needs the client: a comparison that cannot be sent, anywhere in the tree (through
    /// <c>NOT</c> too).
    /// </summary>
    private static bool ContainsExpressionComparison(BooleanExpression expr) => expr switch
    {
        BooleanComparisonExpression => IsExpressionComparison(expr),
        BooleanBinaryExpression bin => ContainsExpressionComparison(bin.FirstExpression) || ContainsExpressionComparison(bin.SecondExpression),
        BooleanParenthesisExpression paren => ContainsExpressionComparison(paren.Expression),
        BooleanNotExpression not => ContainsExpressionComparison(not.Expression),
        _ => false
    };

    /// <summary>
    /// Returns true if the BooleanExpression is a comparison that cannot be pushed to FetchXML. Pushdown-safe
    /// comparisons are strictly column-vs-literal/variable (in either order).
    /// </summary>
    public static bool IsExpressionComparison(BooleanExpression expr)
    {
        if (expr is not BooleanComparisonExpression comp) return false;

        return !IsPushdownSafeComparison(comp);
    }

    /// <summary>
    /// Returns true when a comparison can be represented in FetchXML: column compared to literal/variable value, in
    /// either order.
    /// </summary>
    private static bool IsPushdownSafeComparison(BooleanComparisonExpression comparison)
    {
        return (comparison.FirstExpression is ColumnReferenceExpression
                && IsSimpleLiteral(comparison.SecondExpression))
            || (comparison.SecondExpression is ColumnReferenceExpression
                && IsSimpleLiteral(comparison.FirstExpression));
    }

    /// <summary>
    /// Returns true if the scalar expression is a simple literal value (string, number, null) or a variable reference —
    /// values that FetchXML can handle in condition comparisons.
    /// </summary>
    private static bool IsSimpleLiteral(ScalarExpression expr)
    {
        if (expr is Literal or VariableReference or GlobalVariableExpression)
        {
            return true;
        }

        return expr is UnaryExpression
        {
            UnaryExpressionType: UnaryExpressionType.Negative,
            Expression: Literal
        };
    }
}
