using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Database;
using Npgsql;
using System;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publisher's error taxonomy, by the exceptions actually thrown: the data layer's connection exception, the
    /// providers' own exceptions (both derive from DbException) and timeouts, each found directly, inside an
    /// AggregateException (as a synchronous wait wraps them) or as an inner exception. A stop at once wins over anything
    /// else in the same failure; a cancellation is a shutdown only while the publisher is stopping.
    /// </summary>
    public class PublisherErrorClassifierTests
    {
        sealed class ProviderException(string message) : DbException(message)
        {
        }

        static readonly CancellationToken NotStopping = CancellationToken.None;
        static readonly CancellationToken Stopping = new(canceled: true);

        public static TheoryData<Exception> DatabaseFailures => new()
        {
            new DatabaseConnectionException("An exception occurred while attempting to get an open database connection.", new InvalidOperationException("refused")),
            new AggregateException(new DatabaseConnectionException("An exception occurred while attempting to get an open database connection.")),
            new NpgsqlException("Exception while reading from stream"),
            new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", "55P03"),
            new ProviderException("Execution Timeout Expired."),
            new TimeoutException("The operation has timed out."),
            new InvalidOperationException("The read failed.", new NpgsqlException("Exception while reading from stream", new TimeoutException())),
        };

        [Theory]
        [MemberData(nameof(DatabaseFailures))]
        public void Classify_FindsTheDatabaseExceptionsActuallyThrown(Exception exception)
        {
            Assert.Equal(PublisherErrorKind.Database, PublisherErrorClassifier.Classify(exception, NotStopping));
        }

        [Fact]
        public void Classify_ADestinationsFailure_IsTransientOrPermanent_EvenWithATimeoutOrACancellationInside()
        {
            Assert.Equal(PublisherErrorKind.DestinationTransient, PublisherErrorClassifier.Classify(new DestinationException("Publishing s3://b/k failed: S3 answered 503 SlowDown.", isPermanent: false), NotStopping));
            Assert.Equal(PublisherErrorKind.DestinationPermanent, PublisherErrorClassifier.Classify(new DestinationException("Publishing s3://b/k failed: S3 answered 403 AccessDenied.", isPermanent: true), NotStopping));
            Assert.Equal(PublisherErrorKind.DestinationTransient, PublisherErrorClassifier.Classify(new DestinationException("Publishing s3://b/k failed: TimeoutException.", isPermanent: false, new TimeoutException("The operation has timed out.")), NotStopping));
            Assert.Equal(PublisherErrorKind.DestinationTransient, PublisherErrorClassifier.Classify(new AggregateException(new DestinationException("Publishing s3://b/k failed.", isPermanent: false, new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."))), NotStopping));
            Assert.Equal(PublisherErrorKind.StopAtOnce, PublisherErrorClassifier.Classify(new AggregateException(new DestinationException("Publishing s3://b/k failed.", isPermanent: true), new PublisherStopException("Another publisher took the lease.")), NotStopping));
        }

        [Fact]
        public void Describe_ADestinationsFailure_IsItsOwnMessage()
        {
            var failure = new DestinationException("Publishing s3://b/k failed: S3 answered 403 AccessDenied: Access Denied.", isPermanent: true, new TimeoutException("An inner timeout."));
            Assert.Equal(failure.Message, PublisherErrorClassifier.Describe(new InvalidOperationException("The cycle failed.", failure)));
        }

        [Fact]
        public void Classify_ARefusedStartWinsWhereverItSits_EvenOverAStop()
        {
            var refusal = new StartupRefusedException("Stop and ask: set OverrideSettings:ConfirmNewGeneration.", null);
            Assert.Equal(PublisherErrorKind.RefuseStart, PublisherErrorClassifier.Classify(refusal, NotStopping));
            Assert.Equal(PublisherErrorKind.RefuseStart, PublisherErrorClassifier.Classify(new AggregateException(new PublisherStopException("stop"), refusal), NotStopping));
            Assert.Equal(PublisherErrorKind.RefuseStart, PublisherErrorClassifier.Classify(new InvalidOperationException("wrapped", refusal), Stopping));
            Assert.Same(refusal, PublisherErrorClassifier.FindRefusal(new AggregateException(new InvalidOperationException("wrapped", refusal))));
            Assert.Null(PublisherErrorClassifier.FindRefusal(new PublisherStopException("stop")));
        }

        [Fact]
        public void Classify_AStopAtOnceWinsWhereverItSits()
        {
            var stop = new PublisherStopException("Another publisher took the lease.");
            Assert.Equal(PublisherErrorKind.StopAtOnce, PublisherErrorClassifier.Classify(stop, NotStopping));
            Assert.Equal(PublisherErrorKind.StopAtOnce, PublisherErrorClassifier.Classify(new AggregateException(new DatabaseConnectionException("down"), stop), NotStopping));
            Assert.Equal(PublisherErrorKind.StopAtOnce, PublisherErrorClassifier.Classify(new InvalidOperationException("wrapped", stop), Stopping));
            Assert.Same(stop, PublisherErrorClassifier.FindStop(new AggregateException(new InvalidOperationException("wrapped", stop))));
        }

        [Fact]
        public void Classify_ACancellationIsAShutdownOnlyWhileStopping()
        {
            Assert.Equal(PublisherErrorKind.Shutdown, PublisherErrorClassifier.Classify(new OperationCanceledException(), Stopping));
            Assert.Equal(PublisherErrorKind.Shutdown, PublisherErrorClassifier.Classify(new AggregateException(new TaskCanceledException()), Stopping));
            Assert.Equal(PublisherErrorKind.Interrupted, PublisherErrorClassifier.Classify(new OperationCanceledException(), NotStopping));
            Assert.Equal(PublisherErrorKind.Interrupted, PublisherErrorClassifier.Classify(new NpgsqlException("cancelled", new OperationCanceledException()), NotStopping));
        }

        [Theory]
        [InlineData(unchecked((int)0x80070070))]
        [InlineData(unchecked((int)0x80070027))]
        [InlineData(28)]
        public void Classify_ADiskFullIOExceptionIsAFullWorkingDirectory(int hResult)
        {
            Assert.Equal(PublisherErrorKind.WorkingDirectoryFull, PublisherErrorClassifier.Classify(new IOException("There is not enough space on the disk.", hResult), NotStopping));
            Assert.Equal(PublisherErrorKind.WorkingDirectoryFull, PublisherErrorClassifier.Classify(new AggregateException(new IOException("No space left on device", hResult)), NotStopping));
        }

        [Fact]
        public void Classify_AnythingElseIsUnexpected()
        {
            Assert.Equal(PublisherErrorKind.Unexpected, PublisherErrorClassifier.Classify(new IOException("The file is in use.", unchecked((int)0x80070020)), NotStopping));
            Assert.Equal(PublisherErrorKind.Unexpected, PublisherErrorClassifier.Classify(new InvalidOperationException("A bug."), NotStopping));
            Assert.Equal(PublisherErrorKind.Unexpected, PublisherErrorClassifier.Classify(new AggregateException(new ArgumentException("A bug.")), NotStopping));
            Assert.Null(PublisherErrorClassifier.FindStop(new InvalidOperationException("A bug.")));
        }

        [Fact]
        public void Describe_SaysWhatTheDatabaseSaid()
        {
            var failure = new AggregateException(new DatabaseConnectionException("An exception occurred while attempting to get an open database connection.", new NpgsqlException("Failed to connect to 127.0.0.1:5432", new System.Net.Sockets.SocketException(10061))));
            var description = PublisherErrorClassifier.Describe(failure);
            Assert.StartsWith("Failed to connect to 127.0.0.1:5432 (", description);

            Assert.Equal("The operation has timed out.", PublisherErrorClassifier.Describe(new TimeoutException("The operation has timed out.")));
            Assert.Equal("A bug.", PublisherErrorClassifier.Describe(new InvalidOperationException("A bug.")));
        }
    }
}
