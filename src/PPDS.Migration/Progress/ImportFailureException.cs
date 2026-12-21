using System;

namespace PPDS.Migration.Progress
{
    /// <summary>Carries redacted failure evidence to progress reporters without a completion summary.</summary>
    internal sealed class ImportFailureException : Exception
    {
        public ImportFailureException(MigrationError error) : base(error.Message) => Error = error;

        public MigrationError Error { get; }
    }
}
