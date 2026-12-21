using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using PPDS.Dataverse.BulkOperations;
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
        internal const string MissingRecord = "MISSING_RECORD";
        internal const string MissingRecordInBatch = "MISSING_RECORD_IN_BATCH";
        internal const string UnattributedBatchFault = "UNATTRIBUTED_BATCH_FAULT";
        internal const string DuplicateRecord = "DUPLICATE_RECORD";
        internal const string UnconfirmedWrite = "UNCONFIRMED_WRITE";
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
            @"(?:Entity '(?<entity>\w+)'|(?<entity>\w+)) With Ids? = (?<ids>[^\r\n]+?) Do(?:es)? Not Exist",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex GuidRegex = new(
            @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Dataverse's own wording only: "Principal user (Id=...) is missing prvReadAccount privilege",
        // "SecLib::AccessCheckEx failed ...". Words such as "privilege" or "permission" alone decide nothing:
        // a plug-in's message or a column name can contain them.
        private static readonly Regex PermissionRegex = new(
            @"\bis missing prv\w+ privilege\b|\bSecLib::\w+ failed\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex PrivilegeNameRegex = new(
            @"\b(?:is missing\s+|PrivilegeName:\s*)(?<privilege>prv[a-z0-9_]+)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static string NamedPrivilege(string? message) =>
            PrivilegeNameRegex.Match(message ?? string.Empty).Groups["privilege"].Value;

        // "A record with these values already exists", "A record that has the attribute values ... already exists",
        // "Cannot insert duplicate key", "... a duplicate of the current record already exists".
        private static readonly Regex DuplicateRegex = new(
            @"\bA record (?:with|that has)\b.*\balready exists\b|Cannot insert duplicate key|\ba duplicate of the current record\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// The bulk analyzer matches any ID mentioned in the fault. It can locate candidate
        /// fields, but cannot establish the cause or recommend a repair. Keep the batch indexes
        /// and reference details intact. Only the outer error carries a diagnosis.
        /// </summary>
        internal static IReadOnlyList<BatchFailureDiagnostic>? ReferenceEvidence(
            IReadOnlyList<BatchFailureDiagnostic>? diagnostics)
        {
            if (diagnostics == null || diagnostics.All(d => d.Pattern == string.Empty && d.Suggestion == null))
                return diagnostics;

            return diagnostics.Select(d => new BatchFailureDiagnostic
            {
                RecordId = d.RecordId,
                RecordIndex = d.RecordIndex,
                FieldName = d.FieldName,
                ReferencedId = d.ReferencedId,
                ReferencedEntityName = d.ReferencedEntityName
            }).ToArray();
        }

        /// <summary>
        /// The error's pattern, or an empty string when nothing recognises it.
        /// </summary>
        internal static string Classify(MigrationError error)
        {
            if (error.IsUnconfirmed)
                return UnconfirmedWrite;

            if (!string.IsNullOrEmpty(error.Pattern))
                return error.Pattern!;

            var message = error.Message ?? string.Empty;

            switch (error.ErrorCode)
            {
                case PrivilegeDeniedCode:
                    return DuplicateRegex.IsMatch(message) || DoesNotExistRegex.IsMatch(message)
                        ? string.Empty : PermissionDenied;
                case DuplicateKeyCode:
                case DuplicateRecordsFoundCode:
                case DuplicateRecordEntityKeyCode:
                    return PermissionRegex.IsMatch(message) || DoesNotExistRegex.IsMatch(message)
                        ? string.Empty : DuplicateRecord;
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
        /// Matches the missing object to an Update target by table and ID. A shared fault can
        /// identify a missing target without supplying a server-side row index.
        /// </summary>
        internal static string? MissingRecordPatternFor(
            int? errorCode, string? message, string entityLogicalName, Guid? recordId,
            ISet<Guid>? confirmedSiblingIds, IReadOnlyDictionary<Guid, int>? sharedUpdateTargetCounts = null,
            IReadOnlyList<BatchFailureDiagnostic>? diagnostics = null)
        {
            if (errorCode != ObjectDoesNotExistCode && IsDataverseFaultCode(errorCode))
                return null;

            if (!TryParseDoesNotExist(message, out var table, out var ids))
                return null;

            if (string.Equals(table, entityLogicalName, StringComparison.OrdinalIgnoreCase))
            {
                if (recordId.HasValue && ids.Contains(recordId.Value))
                    return MissingRecord;

                if (ids.Any(id => sharedUpdateTargetCounts?.ContainsKey(id) == true ||
                    confirmedSiblingIds?.Contains(id) == true))
                    return MissingRecordInBatch;
            }

            // A shared missing-object fault alone does not establish a missing lookup on
            // every submitted row. Keep the normal reference classification only when this
            // row actually supplied a reference to the object named in the fault.
            if (sharedUpdateTargetCounts == null)
                return null;

            // If the request repeated a target, its ID cannot distinguish the submitted rows.
            var hasMatchingReference = recordId is Guid target &&
                sharedUpdateTargetCounts.TryGetValue(target, out var occurrences) && occurrences == 1 &&
                diagnostics?.Any(d => d.RecordId == target && ids.Contains(d.ReferencedId) &&
                    string.Equals(table, d.ReferencedEntityName, StringComparison.OrdinalIgnoreCase)) == true;
            return hasMatchingReference ? null : UnattributedBatchFault;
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

            // Without a code, conflicting fault phrases do not justify a specific repair.
            var permission = PermissionRegex.IsMatch(message);
            var duplicate = DuplicateRegex.IsMatch(message);
            if (permission && duplicate)
                return string.Empty;

            if (permission || duplicate)
            {
                if (DoesNotExistRegex.IsMatch(message))
                    return string.Empty;

                return permission ? PermissionDenied : DuplicateRecord;
            }

            var doesNotExist = ClassifyDoesNotExist(message);
            if (doesNotExist.Length > 0)
                return doesNotExist;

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
            if (!TryParseDoesNotExist(message, out var table, out _))
                return string.Empty;

            if (string.Equals(table, EntityNames.SystemUser, StringComparison.OrdinalIgnoreCase))
                return MissingUser;

            if (string.Equals(table, EntityNames.Team, StringComparison.OrdinalIgnoreCase))
                return MissingTeam;

            // Neither message format establishes a parent relationship (#2160).
            return MissingReference;
        }

        private static bool TryParseDoesNotExist(
            string? message,
            out string table,
            out List<Guid> ids)
        {
            table = string.Empty;
            ids = new List<Guid>();

            if (string.IsNullOrEmpty(message))
                return false;

            var match = DoesNotExistRegex.Match(message);
            if (!match.Success || match.NextMatch().Success ||
                PermissionRegex.IsMatch(message) || DuplicateRegex.IsMatch(message))
                return false;

            table = match.Groups["entity"].Value;

            foreach (Match guid in GuidRegex.Matches(match.Groups["ids"].Value))
            {
                if (Guid.TryParse(guid.Value, out var id))
                    ids.Add(id);
            }

            return true;
        }
    }
}
