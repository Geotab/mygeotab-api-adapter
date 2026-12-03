using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Database;
using System.Data.Common;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// What a failure calls for.
    /// </summary>
    public enum PublisherErrorKind
    {
        /// <summary>Refuse the start, with <see cref="PublisherExitCodes.StartupRefused"/>: a refusal in the steps the
        /// cycle runs as its preparation, such as a stop and ask.</summary>
        RefuseStart,

        /// <summary>Stop at once, with <see cref="PublisherExitCodes.StoppedAtOnce"/>.</summary>
        StopAtOnce,

        /// <summary>The publisher is stopping: the failure is the stop's cancellation.</summary>
        Shutdown,

        /// <summary>Work was cancelled while the publisher keeps running, such as a read the maintenance pause ended.</summary>
        Interrupted,

        /// <summary>The destination failed in a way that passes on its own: throttling, a server error, a timeout, a
        /// dropped connection, a lock held too long.</summary>
        DestinationTransient,

        /// <summary>The destination refused in a way that needs the operator: access denied, a missing bucket, container
        /// or file system, a wrong region, a missing credential.</summary>
        DestinationPermanent,

        /// <summary>The database couldn't be reached, or a statement failed or timed out.</summary>
        Database,

        /// <summary>The working directory's disk is full.</summary>
        WorkingDirectoryFull,

        /// <summary>Anything no other kind names.</summary>
        Unexpected
    }

    /// <summary>
    /// Classifies a failure by the exceptions actually thrown, looking through AggregateExceptions and inner exceptions,
    /// since some call paths wrap the data layer's exceptions. Every kind but <see cref="PublisherErrorKind.StopAtOnce"/>
    /// and <see cref="PublisherErrorKind.Shutdown"/> backs off and retries.
    /// </summary>
    public static class PublisherErrorClassifier
    {
        // ERROR_DISK_FULL and ERROR_HANDLE_DISK_FULL as HRESULTs on Windows; ENOSPC, the raw errno .NET carries, on Linux
        // and macOS.
        static readonly int[] diskFullHResults = [unchecked((int)0x80070070), unchecked((int)0x80070027), 28];

        /// <summary>
        /// Classifies <paramref name="exception"/>.
        /// </summary>
        /// <param name="exception">The failure.</param>
        /// <param name="stoppingToken">The token that's cancelled when the publisher stops.</param>
        public static PublisherErrorKind Classify(Exception exception, CancellationToken stoppingToken)
        {
            var exceptions = Flatten(exception).ToList();
            if (exceptions.Any(candidate => candidate is StartupRefusedException))
            {
                return PublisherErrorKind.RefuseStart;
            }
            if (exceptions.Any(candidate => candidate is PublisherStopException))
            {
                return PublisherErrorKind.StopAtOnce;
            }
            // Ahead of cancellation and the database's kinds: a destination's failure can carry an SDK's timeout inside it
            // (a TimeoutException or a TaskCanceledException), and the caller's own cancellation never comes wrapped in one.
            if (exceptions.OfType<DestinationException>().FirstOrDefault() is { } destinationException)
            {
                return destinationException.IsPermanent ? PublisherErrorKind.DestinationPermanent : PublisherErrorKind.DestinationTransient;
            }
            if (exceptions.Any(candidate => candidate is OperationCanceledException))
            {
                return stoppingToken.IsCancellationRequested ? PublisherErrorKind.Shutdown : PublisherErrorKind.Interrupted;
            }
            if (exceptions.Any(candidate => candidate is DatabaseConnectionException || candidate is DbException || candidate is TimeoutException))
            {
                return PublisherErrorKind.Database;
            }
            if (exceptions.Any(candidate => candidate is IOException && diskFullHResults.Contains(candidate.HResult)))
            {
                return PublisherErrorKind.WorkingDirectoryFull;
            }
            return PublisherErrorKind.Unexpected;
        }

        /// <summary>
        /// Returns the first <see cref="StartupRefusedException"/> in <paramref name="exception"/>, if any.
        /// </summary>
        public static StartupRefusedException? FindRefusal(Exception exception)
        {
            return Flatten(exception).OfType<StartupRefusedException>().FirstOrDefault();
        }

        /// <summary>
        /// Returns the first <see cref="PublisherStopException"/> in <paramref name="exception"/>, if any.
        /// </summary>
        public static PublisherStopException? FindStop(Exception exception)
        {
            return Flatten(exception).OfType<PublisherStopException>().FirstOrDefault();
        }

        /// <summary>
        /// Returns the message of the first destination exception in <paramref name="exception"/>, which names the
        /// store's operation, path and error; otherwise the innermost message of the first database exception, for a log
        /// line that says what the database said; otherwise the exception's own message.
        /// </summary>
        public static string Describe(Exception exception)
        {
            var exceptions = Flatten(exception).ToList();
            if (exceptions.OfType<DestinationException>().FirstOrDefault() is { } destinationException)
            {
                return destinationException.Message;
            }
            var databaseException = exceptions.FirstOrDefault(candidate => candidate is DbException || candidate is TimeoutException)
                ?? exceptions.FirstOrDefault(candidate => candidate is DatabaseConnectionException);
            var subject = databaseException ?? exception;
            var innermost = subject;
            while (innermost.InnerException != null && innermost is not AggregateException)
            {
                innermost = innermost.InnerException;
            }
            return innermost == subject ? subject.Message : $"{subject.Message} ({innermost.Message})";
        }

        static IEnumerable<Exception> Flatten(Exception exception)
        {
            var pending = new Stack<Exception>();
            pending.Push(exception);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                yield return current;
                if (current is AggregateException aggregateException)
                {
                    foreach (var innerException in aggregateException.InnerExceptions)
                    {
                        pending.Push(innerException);
                    }
                }
                else if (current.InnerException != null)
                {
                    pending.Push(current.InnerException);
                }
            }
        }
    }
}
