using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using PPDS.Migration.Constants;

namespace PPDS.Migration.Progress
{
    /// <summary>
    /// Gives an import error its pattern. The console summary, the error report, the errors file and the
    /// summary file all use this one classifier, so they label an error the same way.
    /// </summary>
    /// <remarks>
    /// In order: the pattern the importer assigned (<see cref="MigrationError.Pattern"/>); then the Dataverse
    /// fault code, when it is one listed here (any other Dataverse code means no pattern); then, only for an
    /// error without a Dataverse code, fixed Dataverse phrases in the message. An error none of these
    /// recognises gets no pattern, so it is given no label and no advice.
    /// </remarks>
    internal static class ImportErrorClassifier
    {
        internal const string PoolExhaustion = "POOL_EXHAUSTION";
        internal const string MissingUser = "MISSING_USER";
        internal const string MissingTeam = "MISSING_TEAM";
        internal const string MissingReference = "MISSING_REFERENCE";
        internal const string MissingParent = "MISSING_PARENT";
        internal const string MissingRecord = "MISSING_RECORD";
        internal const string MissingRecordInBatch = "MISSING_RECORD_IN_BATCH";
        internal const string DuplicateRecord = "DUPLICATE_RECORD";
        internal const string PermissionDenied = "PERMISSION_DENIED";
        internal const string BulkNotSupported = "BULK_NOT_SUPPORTED";

        // Dataverse fault codes (Microsoft's published web service error codes).
        /// <summary>ObjectDoesNotExist: a record (or other object) named in the request does not exist.</summary>
        internal const int ObjectDoesNotExistCode = unchecked((int)0x80040217);
        /// <summary>PrivilegeDenied: the caller lacks a privilege.</summary>
        internal const int PrivilegeDeniedCode = unchecked((int)0x80040220);
        /// <summary>DuplicateRecord: "Cannot insert duplicate key".</summary>
        internal const int DuplicateKeyCode = unchecked((int)0x80040237);
        /// <summary>DuplicateRecordsFound: a duplicate detection rule found a duplicate.</summary>
        internal const int DuplicateRecordsFoundCode = unchecked((int)0x80040333);
        /// <summary>DuplicateRecordEntityKey: another record has the same alternate key values.</summary>
        internal const int DuplicateRecordEntityKeyCode = unchecked((int)0x80060892);

        // "Entity 'contact' With Id = <id> Does Not Exist" or "contact With Id(s) = <ids> Do(es) Not Exist".
        private static readonly Regex DoesNotExistRegex = new(
            @"(?:Entity '(?<entity>\w+)'|(?<bare>\w+)) With Ids? = (?<ids>.+?) Do(?:es)? Not Exist",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex GuidRegex = new(
            @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Dataverse's own wording only: "Principal user (Id=...) is missing prvReadAccount privilege",
        // "SecLib::AccessCheckEx failed ...". Words such as "privilege" or "permission" alone decide nothing:
        // a plug-in's message or a column name can contain them.
        // Checked before the duplicate phrases: a privilege name can contain "Duplicate" (prvReadDuplicateRule).
        private static readonly Regex PermissionRegex = new(
            @"\bis missing prv\w+ privilege\b|\bSecLib::\w+ failed\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // "A record with these values already exists", "A record that has the attribute values ... already exists",
        // "Cannot insert duplicate key", "... a duplicate of the current record already exists".
        private static readonly Regex DuplicateRegex = new(
            @"\bA record (?:with|that has)\b.*\balready exists\b|Cannot insert duplicate key|\ba duplicate of the current record\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// The error's pattern, or an empty string when nothing recognises it.
        /// </summary>
        internal static string Classify(MigrationError error)
        {
            if (!string.IsNullOrEmpty(error.Pattern))
                return error.Pattern!;

            var message = error.Message ?? string.Empty;

            switch (error.ErrorCode)
            {
                case PrivilegeDeniedCode:
                    return PermissionDenied;
                case DuplicateKeyCode:
                case DuplicateRecordsFoundCode:
                case DuplicateRecordEntityKeyCode:
                    return DuplicateRecord;
                case ObjectDoesNotExistCode:
                    // The code says something does not exist; only the text says which record.
                    return ClassifyDoesNotExist(message);
            }

            // Another Dataverse fault code (a plug-in's, an invalid argument, ...) says what the error is, and it
            // is none of the patterns: its text is not read as one of them.
            if (IsDataverseFaultCode(error.ErrorCode))
                return string.Empty;

            return ClassifyText(message);
        }

        /// <summary>
        /// Whether the code is a Dataverse fault code. Those are HRESULTs with the high bit set (negative as an
        /// int). Not one: no code, -1 (what the importer records when there was none) or an elastic table's
        /// per-record HTTP status (a small positive number).
        /// </summary>
        private static bool IsDataverseFaultCode(int? code) => code is < 0 and not -1;

        /// <summary>
        /// For a failed write in Update mode: <see cref="MissingRecord"/> when the error says this record does
        /// not exist, <see cref="MissingRecordInBatch"/> when it names another record sent for update (on a
        /// standard table one missing record fails its whole batch with that one message), otherwise null.
        /// Applies to a "Does Not Exist" error naming the written table, with the ObjectDoesNotExist code or no
        /// Dataverse code. Dataverse gives a missing lookup target the same text, so only the importer, which
        /// knows the operation and the records sent, can tell the two apart.
        /// </summary>
        internal static string? MissingRecordPatternFor(
            int? errorCode,
            string? message,
            string entityLogicalName,
            Guid? recordId,
            ISet<Guid> recordIdsSent)
        {
            if (errorCode != ObjectDoesNotExistCode && IsDataverseFaultCode(errorCode))
                return null;

            if (!TryParseDoesNotExist(message, out var table, out var ids, out _))
                return null;

            if (!string.Equals(table, entityLogicalName, StringComparison.OrdinalIgnoreCase))
                return null;

            if (recordId.HasValue && ids.Contains(recordId.Value))
                return MissingRecord;

            foreach (var id in ids)
            {
                if (recordIdsSent.Contains(id))
                    return MissingRecordInBatch;
            }

            return null;
        }

        private static string ClassifyText(string message)
        {
            if (string.IsNullOrEmpty(message))
                return string.Empty;

            // Pool exhaustion - our own infrastructure error
            if (message.Contains("pool exhausted", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("PoolExhaustedException", StringComparison.OrdinalIgnoreCase))
            {
                return PoolExhaustion;
            }

            var doesNotExist = ClassifyDoesNotExist(message);
            if (doesNotExist.Length > 0)
                return doesNotExist;

            if (PermissionRegex.IsMatch(message))
                return PermissionDenied;

            if (DuplicateRegex.IsMatch(message))
                return DuplicateRecord;

            // REQUIRED_FIELD is not guessed: no Dataverse code or wording for it is known, and the words
            // "required" and "field" also appear in errors about other things.

            if (message.Contains("not enabled on the entity", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("Multiple is not supported", StringComparison.OrdinalIgnoreCase))
            {
                return BulkNotSupported;
            }

            return string.Empty;
        }

        /// <summary>
        /// Classifies a "Does Not Exist" message by the table it names: a user, a team, or another record.
        /// Empty when the message does not name a missing record.
        /// </summary>
        private static string ClassifyDoesNotExist(string message)
        {
            if (!TryParseDoesNotExist(message, out var table, out _, out var entityForm))
                return string.Empty;

            if (string.Equals(table, EntityNames.SystemUser, StringComparison.OrdinalIgnoreCase))
                return MissingUser;

            if (string.Equals(table, EntityNames.Team, StringComparison.OrdinalIgnoreCase))
                return MissingTeam;

            return entityForm ? MissingReference : MissingParent;
        }

        private static bool TryParseDoesNotExist(
            string? message,
            out string table,
            out List<Guid> ids,
            out bool entityForm)
        {
            table = string.Empty;
            ids = new List<Guid>();
            entityForm = false;

            if (string.IsNullOrEmpty(message))
                return false;

            var match = DoesNotExistRegex.Match(message);
            if (!match.Success)
                return false;

            entityForm = match.Groups["entity"].Success;
            table = entityForm ? match.Groups["entity"].Value : match.Groups["bare"].Value;

            foreach (Match guid in GuidRegex.Matches(match.Groups["ids"].Value))
            {
                if (Guid.TryParse(guid.Value, out var id))
                    ids.Add(id);
            }

            return true;
        }
    }
}
