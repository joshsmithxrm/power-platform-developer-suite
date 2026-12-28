using System;

namespace PPDS.Dataverse.BulkOperations;

/// <summary>
/// Recognises Dataverse's answer that a table has no CreateMultiple, UpdateMultiple or UpsertMultiple. Such a request was
/// refused before it ran, so its records can be written one at a time.
/// </summary>
internal static class BulkMessageRefusal
{
    /// <summary>Whether <paramref name="message"/> says that the table does not take the bulk request.</summary>
    /// <remarks>
    /// The wording differs by table:
    /// <list type="bullet">
    ///   <item>"is not enabled on the entity" (team)</item>
    ///   <item>"does not support entities of type" (queue)</item>
    ///   <item>"UpsertMultiple is not supported for Activity entity" (phonecall, most activities)</item>
    ///   <item>"has a metadata inconsistency that prevents CreateMultiple or UpdateMultiple operations" (chat)</item>
    /// </list>
    /// </remarks>
    public static bool IsMissingMessage(string? message) =>
        !string.IsNullOrEmpty(message) &&
        (message.Contains("is not enabled on the entity", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("does not support entities of type", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("Multiple is not supported for", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("prevents CreateMultiple or UpdateMultiple", StringComparison.OrdinalIgnoreCase));
}
