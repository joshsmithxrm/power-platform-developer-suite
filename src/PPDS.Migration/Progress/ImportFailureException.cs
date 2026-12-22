using System;

namespace PPDS.Migration.Progress
{
    /// <summary>Carries redacted failure evidence to progress reporters without a completion summary.</summary>
    internal sealed class ImportFailureException : Exception
    {
        public ImportFailureException(MigrationError error, int unconfirmedCount = 0) : base(error.Message)
        {
            Error = error;
            UnconfirmedCount = unconfirmedCount;
        }

        public int UnconfirmedCount { get; }

        public MigrationError Error { get; }
    }
}
