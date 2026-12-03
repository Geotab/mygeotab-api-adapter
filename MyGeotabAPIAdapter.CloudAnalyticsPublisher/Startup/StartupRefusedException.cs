namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// A start-up check refused the start. The message names every problem found, one per line, so an operator can fix
    /// them all before the next start.
    /// </summary>
    public class StartupRefusedException : Exception
    {
        /// <summary>
        /// The problems found, each a sentence that names its setting, object or right.
        /// </summary>
        public IReadOnlyList<string> Problems { get; }

        /// <summary>
        /// Initializes a new instance of the <see cref="StartupRefusedException"/> class.
        /// </summary>
        /// <param name="summary">What was being checked.</param>
        /// <param name="problems">The problems found; at least one.</param>
        /// <param name="innerException">The exception behind the refusal, if any.</param>
        public StartupRefusedException(string summary, IReadOnlyList<string> problems, Exception? innerException = null)
            : base(BuildMessage(summary, problems), innerException)
        {
            Problems = problems;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="StartupRefusedException"/> class with a single problem.
        /// </summary>
        /// <param name="problem">The problem, a sentence that names its setting, object or right.</param>
        /// <param name="innerException">The exception behind the refusal, if any.</param>
        public StartupRefusedException(string problem, Exception? innerException = null)
            : base(problem, innerException)
        {
            Problems = [problem];
        }

        static string BuildMessage(string summary, IReadOnlyList<string> problems)
        {
            return problems.Count == 0 ? summary : $"{summary}{Environment.NewLine}- {string.Join($"{Environment.NewLine}- ", problems)}";
        }
    }
}
