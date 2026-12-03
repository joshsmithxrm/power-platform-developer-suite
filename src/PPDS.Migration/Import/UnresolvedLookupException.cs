using System;
using System.Collections.Generic;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Stops an import when a lookup cannot be resolved, <see cref="ImportOptions.SkipUnresolvedLookups"/>
    /// is false and <see cref="ImportOptions.ContinueOnError"/> is false. Carries one error per failed record
    /// so the importer can report every one of them in the result.
    /// </summary>
    internal sealed class UnresolvedLookupException : Exception
    {
        public UnresolvedLookupException(IReadOnlyList<MigrationError> errors)
            : base(BuildMessage(errors))
        {
            Errors = errors;
        }

        public IReadOnlyList<MigrationError> Errors { get; }

        /// <summary>The error-report pattern of the error that records this stop.</summary>
        public const string ErrorPattern = "UNRESOLVED_LOOKUP";

        private static string BuildMessage(IReadOnlyList<MigrationError> errors)
        {
            var first = errors.Count > 0 ? " " + errors[0].Message : string.Empty;
            return $"Import stopped after the records were written and before any deferred lookup, file upload, " +
                   $"state or status change, duplicate rule publication or many-to-many association was applied: {errors.Count} record(s) have a " +
                   $"lookup that could not be resolved.{first}";
        }
    }
}
