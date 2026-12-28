using System;

namespace PPDS.Migration.Progress
{
    /// <summary>Carries redacted failure evidence to progress reporters without a completion summary.</summary>
    internal sealed class ImportFailureException : Exception
    {
        public ImportFailureException(MigrationError error, int unconfirmedCount = 0, int? rejectedCount = null, int? notAttemptedCount = null, string? message = null, Exception? cause = null)
            : base(message ?? error.Message, cause)
        {
            Error = error;
            UnconfirmedCount = unconfirmedCount;
            RejectedCount = rejectedCount;
            NotAttemptedCount = notAttemptedCount;
        }

        public int? RejectedCount { get; }

        public int? NotAttemptedCount { get; }

        public int UnconfirmedCount { get; }

        public MigrationError Error { get; }
    }
}
