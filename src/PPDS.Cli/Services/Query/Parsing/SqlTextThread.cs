using System.Runtime.ExceptionServices;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.Query.Parsing;

/// <summary>
/// Runs work on SQL text where its nesting cannot end the process (#1952).
/// </summary>
/// <remarks>
/// The parser and everything that walks its tree call themselves once per level of nesting, and nothing can catch a
/// stack overflow. So the text is bounded, and the work gets a thread whose stack fits the deepest nesting that a text
/// of that length can hold. All work on the tree belongs inside, not only the parsing.
/// </remarks>
internal static class SqlTextThread
{
    /// <summary>The longest text that is read.</summary>
    internal const int MaxLength = 200_000;

    /// <summary>
    /// The most parentheses that may be open at one place. The parser's time grows with the square of it: around a
    /// condition, 90,000 took half a minute, and this many take less than a second. Around joined tables it is far slower:
    /// 2,000 took half a minute.
    /// </summary>
    internal const int MaxOpenParentheses = 5_000;

    /// <summary>
    /// The parser needs at most 2,640 bytes of stack for one token, the worst case measured for #1952, and a token has
    /// at least one character.
    /// </summary>
    private const int StackBytesPerCharacter = 3_200;

    private const int BaseStackBytes = 16 * 1024 * 1024;

    /// <summary>Says why a text is not read, such as "is too long"; null for a text that is.</summary>
    internal static string? WhyNotRead(string text)
    {
        if (text.Length > MaxLength)
        {
            return $"is too long ({text.Length:N0} characters; the limit is {MaxLength:N0})";
        }

        // Parentheses in quoted text and comments count too; reading those apart is not worth it at this limit.
        var open = 0;
        foreach (var character in text)
        {
            open += character switch { '(' => 1, ')' => -1, _ => 0 };
            if (open > MaxOpenParentheses)
            {
                return $"has too many parentheses inside each other (the limit is {MaxOpenParentheses:N0})";
            }
        }

        return null;
    }

    /// <summary>Refuses a text that is too long or too deep, or runs <paramref name="work"/> and waits for it.</summary>
    /// <param name="text">The SQL text that the work reads.</param>
    /// <param name="name">What the text is, for the refusal, such as "The filter".</param>
    /// <param name="errorCode">The code of the refusal.</param>
    /// <param name="work">The work. Its exceptions reach the caller as they are.</param>
    /// <param name="advice">What the user can do about a refusal, as a sentence.</param>
    internal static T Run<T>(string text, string name, string errorCode, Func<T> work, string? advice = null)
    {
        if (WhyNotRead(text) is { } reason)
        {
            throw new PpdsException(errorCode, $"{name} {reason}.{(advice is null ? "" : " " + advice)}");
        }

        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
            },
            BaseStackBytes + (text.Length * StackBytesPerCharacter))
        {
            IsBackground = true,
            Name = "PPDS SQL text"
        };
        thread.Start();
        thread.Join();

        failure?.Throw();
        return result;
    }
}
