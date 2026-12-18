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
    /// instance. The only <c>NOT</c> left is one over a predicate that cannot be negated exactly here (for example
    /// <c>NOT EXISTS</c>); see <see cref="IsResidualNot"/>.
    /// </summary>
    public static BooleanExpression PushNotInward(BooleanExpression condition)
    {
        switch (condition)
        {
            case BooleanNotExpression not:
                return Negate(not.Expression) ?? not;

            case BooleanParenthesisExpression paren:
            {
                var inner = PushNotInward(paren.Expression);
                return ReferenceEquals(inner, paren.Expression) ? paren : Paren(inner);
            }

            case BooleanBinaryExpression binary:
            {
                var first = PushNotInward(binary.FirstExpression);
                var second = PushNotInward(binary.SecondExpression);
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
    private static BooleanExpression? Negate(BooleanExpression condition)
    {
        switch (condition)
        {
            case BooleanParenthesisExpression paren:
                return Negate(paren.Expression) is { } negatedInner ? Paren(negatedInner) : null;

            case BooleanNotExpression not:
                // NOT (NOT x) is true exactly where x is true.
                return PushNotInward(not.Expression);

            case BooleanBinaryExpression binary:
            {
                // De Morgan: under three-valued logic, (a AND b) is false exactly where a is false or b is false,
                // and (a OR b) is false exactly where both are false.
                var first = Negate(binary.FirstExpression) ?? Residual(binary.FirstExpression);
                var second = Negate(binary.SecondExpression) ?? Residual(binary.SecondExpression);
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

    private static BooleanNotExpression Residual(BooleanExpression leaf)
        => new() { Expression = PushNotInward(leaf) };

    private static BooleanParenthesisExpression Paren(BooleanExpression inner)
        => inner as BooleanParenthesisExpression ?? new BooleanParenthesisExpression { Expression = inner };

    private static BooleanBinaryExpression Binary(
        BooleanBinaryExpressionType type, BooleanExpression first, BooleanExpression second)
        => new() { BinaryExpressionType = type, FirstExpression = first, SecondExpression = second };

    /// <summary>
    /// True for a <c>NOT</c> that <see cref="PushNotInward"/> left in place: it is never sent to Dataverse and is
    /// evaluated client-side.
    /// </summary>
    public static bool IsResidualNot(BooleanExpression condition) => condition is BooleanNotExpression;

    // ───────────── What is evaluated client-side ─────────────

    /// <summary>
    /// Returns the part of a WHERE clause (already passed through <see cref="PushNotInward"/>) that must be evaluated
    /// client-side, or null when everything is sent to Dataverse. Under AND only the conjuncts that need the client are
    /// returned; an OR that holds any such condition is returned whole, because it is not sent at all.
    /// </summary>
    public static BooleanExpression? ExtractClientSideFilter(BooleanExpression? where)
    {
        if (where is null) return null;

        if (IsExpressionComparison(where) || IsResidualNot(where)) return where;

        if (where is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } andExpr)
        {
            var leftClient = ExtractClientSideFilter(andExpr.FirstExpression);
            var rightClient = ExtractClientSideFilter(andExpr.SecondExpression);

            if (leftClient != null && rightClient != null)
            {
                // Both sides have client conditions — keep the AND
                return where;
            }
            return leftClient ?? rightClient;
        }

        if (where is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } orExpr)
        {
            return ContainsClientSideCondition(orExpr) ? where : null;
        }

        if (where is BooleanParenthesisExpression parenExpr)
        {
            return ExtractClientSideFilter(parenExpr.Expression);
        }

        return null;
    }

    /// <summary>
    /// True when the condition holds a comparison that cannot be sent to Dataverse or a <c>NOT</c> left in place by
    /// <see cref="PushNotInward"/>.
    /// </summary>
    public static bool ContainsClientSideCondition(BooleanExpression expr)
    {
        return expr switch
        {
            BooleanComparisonExpression => IsExpressionComparison(expr),
            BooleanBinaryExpression bin => ContainsClientSideCondition(bin.FirstExpression)
                                          || ContainsClientSideCondition(bin.SecondExpression),
            BooleanParenthesisExpression paren => ContainsClientSideCondition(paren.Expression),
            BooleanNotExpression => true,
            _ => false
        };
    }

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
