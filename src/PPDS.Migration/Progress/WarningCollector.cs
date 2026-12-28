using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace PPDS.Migration.Progress
{
    /// <summary>
    /// Thread-safe implementation of <see cref="IWarningCollector"/>.
    /// </summary>
    internal class WarningCollector : IWarningCollector
    {
        private readonly ConcurrentQueue<ImportWarning> _warnings = new();

        /// <inheritdoc />
        public void AddWarning(ImportWarning warning)
        {
            _warnings.Enqueue(warning);
        }

        /// <inheritdoc />
        public IReadOnlyList<ImportWarning> GetWarnings()
        {
            return _warnings.ToList().AsReadOnly();
        }

        /// <inheritdoc />
        public int Count => _warnings.Count;
    }
}
