using Amazon.Runtime;
using Amazon.Runtime.Internal;
using Amazon.S3;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// The S3 client the publisher builds: the SDK's own client, with the SDK's generic standard retry policy in place
    /// of the S3 one. After any 400 whose error names no region, the S3 policy looks the bucket's region up itself: it
    /// builds a client of its own and sends a presigned <c>HEAD http://&lt;bucket&gt;.s3.us-east-1.amazonaws.com/</c>,
    /// over plain HTTP and past the configured transport and every proxy setting, carrying the access key ID, a
    /// signature valid for 24 hours and any session token. The publisher's region is a required setting and is never
    /// corrected, so it needs none of that. The generic policy retries what the S3 one retries otherwise: throttling,
    /// server errors, <c>RequestTimeout</c> and dropped connections, with the configuration's retry count. A 400 that
    /// names the right region, which the S3 policy would re-sign and retry, fails at once instead.
    /// </summary>
    public sealed class PublisherS3Client : AmazonS3Client
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherS3Client"/> class with the AWS default credential chain.
        /// </summary>
        /// <param name="config">The client's settings, from <see cref="S3Destination.CreateClientConfig"/>.</param>
#pragma warning disable RS0030 // The one place the stock client's constructors may be called.
        public PublisherS3Client(AmazonS3Config config)
            : base(config)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherS3Client"/> class with the given credentials.
        /// </summary>
        /// <param name="credentials">The credentials, from a named profile.</param>
        /// <param name="config">The client's settings, from <see cref="S3Destination.CreateClientConfig"/>.</param>
        public PublisherS3Client(AWSCredentials credentials, AmazonS3Config config)
            : base(credentials, config)
        {
        }
#pragma warning restore RS0030

        /// <summary>
        /// The retry policies of the client's retry handlers, for the test that pins the swap.
        /// </summary>
        internal IReadOnlyList<RetryPolicy> RetryPolicies => RuntimePipeline.Handlers.OfType<RetryHandler>().Select(handler => handler.RetryPolicy).ToList();

        /// <inheritdoc/>
        protected override void CustomizeRuntimePipeline(RuntimePipeline pipeline)
        {
            base.CustomizeRuntimePipeline(pipeline);
            pipeline.ReplaceHandler<RetryHandler>(new RetryHandler(new StandardRetryPolicy(Config)));
        }
    }
}
