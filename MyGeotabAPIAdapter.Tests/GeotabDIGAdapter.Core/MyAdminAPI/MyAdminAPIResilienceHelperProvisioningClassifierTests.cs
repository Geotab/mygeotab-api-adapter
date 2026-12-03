using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using Geotab.Checkmate.Web;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using NLog;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering how <see cref="MyAdminAPIResilienceHelper"/> classifies the failure of a provisioning request: MyAdmin
    /// answered, MyAdmin provably rejected the request before processing it, or neither, so that the outcome is unknown. The
    /// exceptions are built, from the MyAdmin client's real types, in the shapes the client was seen to throw against a
    /// local server for each failure.
    /// </summary>
    public class MyAdminAPIResilienceHelperProvisioningClassifierTests
    {
        const string Url = "http://127.0.0.1:50119/v2/MyAdminApi.ashx/apiv1";

        public enum Shape
        {
            MyAdminExceptionAnswer,
            SqlExceptionAnswer,
            SessionExpiredAnswer,
            NotSupportedAnswerInTheSandbox,
            Http429,
            ConnectionRefused,
            NameNotResolved,
            SecureConnectionFailed,
            ProxyTunnelFailed,
            ConnectionClosedAfterTheRequest,
            Http500,
            Http502,
            Http503,
            Http504,
            Http500NamingUnauthorized,
            RequestCancelled,
            ClientTimeout,
            RequestTimeout,
            UnreadableAnswer,
        }

        static WebServerInvokerJsonException Answer(string type, string message) =>
            new($"WebServerInvoker exception in a call to 'ProvisionDevicesBulk': '{type} {type}: {type}: {message}'", null, null);

        // The client's shape for an HTTP error status: the status on the outer exception, then the response, then the body.
        static HttpRequestException HttpError(HttpStatusCode statusCode, string body) =>
            new(HttpRequestError.Unknown, body, new ResponseFailException(Url, statusCode, body, new HttpRequestException(body)), statusCode);

        // The client's shape for a failure before any status: the request error on the inner exception.
        static HttpRequestException TransportError(HttpRequestError requestError, string message, Exception inner) =>
            new(HttpRequestError.Unknown, message, new ResponseFailException(Url, HttpStatusCode.Unused, message, new HttpRequestException(requestError, message, inner)), HttpStatusCode.Unused);

        static Exception Build(Shape shape) => shape switch
        {
            Shape.MyAdminExceptionAnswer => Answer("MyAdminException", "Error provisioning devices"),
            Shape.SqlExceptionAnswer => Answer("SqlException", "Timeout expired"),
            Shape.SessionExpiredAnswer => Answer("SessionExpiredException", "Session expired"),
            Shape.NotSupportedAnswerInTheSandbox => new NotSupportedException("WebServerInvoker exception in a call to 'ProvisionDevicesBulk': 'NotSupportedException NotSupportedException: NotSupportedException: ProvisionDevicesBulk is not supported in the sandbox environment.'", Answer("NotSupportedException", "ProvisionDevicesBulk is not supported in the sandbox environment.")),
            Shape.Http429 => HttpError(HttpStatusCode.TooManyRequests, "API calls quota exceeded! Maximum admitted 10 per 1m."),
            Shape.ConnectionRefused => TransportError(HttpRequestError.ConnectionError, "No connection could be made because the target machine actively refused it. (127.0.0.1:50139)", new SocketException((int)SocketError.ConnectionRefused)),
            Shape.NameNotResolved => TransportError(HttpRequestError.NameResolutionError, "No such host is known.", new SocketException((int)SocketError.HostNotFound)),
            Shape.SecureConnectionFailed => TransportError(HttpRequestError.SecureConnectionError, "The SSL connection could not be established.", new IOException("handshake failed")),
            Shape.ProxyTunnelFailed => TransportError(HttpRequestError.ProxyTunnelError, "The proxy tunnel request failed.", null),
            Shape.ConnectionClosedAfterTheRequest => TransportError(HttpRequestError.ResponseEnded, "An error occurred while sending the request.", new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely. (ResponseEnded)")),
            Shape.Http500 => HttpError(HttpStatusCode.InternalServerError, "{\"error\":{\"message\":\"Simulated failure\"}}"),
            Shape.Http502 => HttpError(HttpStatusCode.BadGateway, "Bad Gateway"),
            Shape.Http503 => HttpError(HttpStatusCode.ServiceUnavailable, "Service temporarily unavailable"),
            Shape.Http504 => HttpError(HttpStatusCode.GatewayTimeout, "Gateway Timeout"),
            Shape.Http500NamingUnauthorized => HttpError(HttpStatusCode.InternalServerError, "<html>Error 0x80004005 trace 401a Unauthorized SessionExpiredException 429</html>"),
            Shape.RequestCancelled => new TaskCanceledException("A task was canceled."),
            // The MyAdmin client's own timeout, past which it waits for no answer.
            Shape.ClientTimeout => new TimeoutException("Operation 'WebServerInvoker.InvokeJsonRpcCoreAsync' has timed out."),
            // The request's own timeout, as the helper reports it.
            Shape.RequestTimeout => new TimeoutException("MyAdmin did not answer ProvisionDevicesBulk within 50 seconds.", new TaskCanceledException()),
            _ => new InvalidOperationException("Error getting json response. HttpStatusCode: OK", new JsonException("'tru' is an invalid JSON literal. Expected the literal 'true'.")),
        };

        [Theory]
        [InlineData(Shape.MyAdminExceptionAnswer)]
        [InlineData(Shape.SqlExceptionAnswer)]
        [InlineData(Shape.SessionExpiredAnswer)]
        [InlineData(Shape.NotSupportedAnswerInTheSandbox)]
        public void AMyAdminAnswer_IsAnAnswer_AndNotARejectionBeforeProcessing(Shape shape)
        {
            var exception = Build(shape);

            Assert.True(MyAdminAPIResilienceHelper.IsMyAdminJsonRpcAnswer(exception));
            Assert.False(MyAdminAPIResilienceHelper.IsMyAdminProvisioningRequestRejectedBeforeProcessing(exception));
        }

        [Theory]
        [InlineData(Shape.Http429)]
        [InlineData(Shape.ConnectionRefused)]
        [InlineData(Shape.NameNotResolved)]
        [InlineData(Shape.SecureConnectionFailed)]
        [InlineData(Shape.ProxyTunnelFailed)]
        public void ARateLimitOrAConnectionNeverMade_IsARejectionBeforeProcessing_AndNotAnAnswer(Shape shape)
        {
            var exception = Build(shape);

            Assert.True(MyAdminAPIResilienceHelper.IsMyAdminProvisioningRequestRejectedBeforeProcessing(exception));
            Assert.False(MyAdminAPIResilienceHelper.IsMyAdminJsonRpcAnswer(exception));
        }

        [Theory]
        [InlineData(Shape.ConnectionClosedAfterTheRequest)]
        [InlineData(Shape.Http500)]
        [InlineData(Shape.Http502)]
        [InlineData(Shape.Http503)]
        [InlineData(Shape.Http504)]
        [InlineData(Shape.Http500NamingUnauthorized)]
        [InlineData(Shape.RequestCancelled)]
        [InlineData(Shape.ClientTimeout)]
        [InlineData(Shape.RequestTimeout)]
        [InlineData(Shape.UnreadableAnswer)]
        public void AFailureAfterTheRequestMayHaveReachedMyAdmin_IsNeitherAnAnswerNorARejectionBeforeProcessing(Shape shape)
        {
            var exception = Build(shape);

            Assert.False(MyAdminAPIResilienceHelper.IsMyAdminJsonRpcAnswer(exception));
            Assert.False(MyAdminAPIResilienceHelper.IsMyAdminProvisioningRequestRejectedBeforeProcessing(exception));
        }

        [Theory]
        [InlineData("WebServerInvoker exception in a call to 'ProvisionDevicesBulk': 'MyAdminException MyAdminException: MyAdminException: Error provisioning devices'", "MyAdminException")]
        [InlineData("WebServerInvoker exception in a call to 'ProvisionDeviceToAccount': 'SqlException SqlException: SqlException: Timeout expired'", "SqlException")]
        [InlineData("WebServerInvoker exception in a call to 'ProvisionDevicesBulk': 'NotSupportedException NotSupportedException: NotSupportedException: ProvisionDevicesBulk is not supported in the sandbox environment.'", "NotSupportedException")]
        [InlineData("{\"error\":{\"message\":\"Simulated failure\"}}", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void GetMyAdminJsonRpcErrorType_ReadsTheTypeMyAdminNamed(string message, string expectedType)
        {
            Assert.Equal(expectedType, MyAdminAPIResilienceHelper.GetMyAdminJsonRpcErrorType(message));
        }

        // A MyAdminException or NotSupportedException answer is a business rejection only for some messages (see the theories
        // below); the other business-rejection types are rejections whatever the message.
        [Theory]
        [InlineData("MyAdminException", "Invalid ERP", true)]
        [InlineData("ArgumentException", "rejected", true)]
        [InlineData("InvalidDataException", "rejected", true)]
        [InlineData("DuplicateException", "rejected", true)]
        [InlineData("SecurityException", "rejected", true)]
        [InlineData("UserAuthenticationException", "rejected", true)]
        [InlineData("MyAdminException", "rejected", false)]
        [InlineData("SqlException", "rejected", false)]
        [InlineData("NotSupportedException", "rejected", false)]
        [InlineData("SessionExpiredException", "rejected", false)]
        public void IsMyAdminBusinessRejection_IsTrueOnlyForMyAdminsBusinessRejectionTypes(string type, string message, bool expected)
        {
            Assert.Equal(expected, MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection($"WebServerInvoker exception in a call to 'ProvisionDeviceToAccount': '{type} {type}: {type}: {message}'"));
        }

        [Fact]
        public void IsMyAdminBusinessRejection_IsFalseForAMessageWhoseTypeCantBeRead()
        {
            Assert.False(MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection("MyAdminException: Invalid ERP"));
        }

        // MyAdmin's messages for the checks it runs on a provisioning request before it provisions anything.
        [Theory]
        [InlineData("No credentials provided. Supply a Bearer token or a valid apiKey and sessionId.")]
        [InlineData("Unspecified erpNo.")]
        [InlineData("Invalid ERP")]
        [InlineData("ERP Account is invalid")]
        [InlineData("Account cannot be found.")]
        [InlineData("User is not permitted to make request")]
        [InlineData("Invalid Product ID")]
        [InlineData("Invalid quantity; quantity must be between 1-1000.")]
        [InlineData("Must provide subscription plan when registering OEM devices")]
        [InlineData("SubscriptionPlan provided is not valid for productId provided")]
        [InlineData("Hardware ID must be greater than 0")]
        [InlineData("CVAAS product code used; CVAAS devices can only be registered when provided with an existing GO device hardware ID")]
        [InlineData("Device contract is inactive for given hardware ID")]
        [InlineData("Hardware ID is only allowed when registering CVAAS devices")]
        [InlineData("Hardware ID is required when registering CVAAS devices")]
        [InlineData("Promo Code SPRING25 is not valid for account ERP01")]
        public void IsMyAdminBusinessRejection_IsTrueForAMyAdminExceptionWithMyAdminsVerdictOnTheRequest(string message)
        {
            Assert.True(MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection($"WebServerInvoker exception in a call to 'ProvisionDevicesBulk': 'MyAdminException MyAdminException: MyAdminException: {message}'"));
        }

        // MyAdmin also answers with a MyAdminException when something behind it fails, during or after a provisioning: its
        // gateway, a failed slot of a bulk provisioning, devices it could not read back, the OEM registry, or billing. Those,
        // and any message MyAdmin's provisioning checks don't give, are not its verdict on the request.
        [Theory]
        [InlineData("MyAdminException", "Remote server encountered exception", false)]
        [InlineData("MyAdminException", "Error provisioning devices", false)]
        [InlineData("MyAdminException", "Unable to retrieve devices for serial numbers generated.", false)]
        [InlineData("MyAdminException", "Response from OEM middleware: Bad Gateway. Error adding device to OEM registry.", false)]
        [InlineData("MyAdminException", "Missing required info for device provisioning.", false)]
        [InlineData("MyAdminException", "Error getting hardware id from production api.", false)]
        [InlineData("MyAdminException", "Subscription plan not valid", false)]
        [InlineData("MyAdminException", "Valid account required", false)]
        [InlineData("MyAdminException", "No device contracts found for immediate billing.", false)]
        [InlineData("MyAdminException", "Unable to find account ID", false)]
        // The gateway's own error follows MyAdmin's message, and never makes it a verdict.
        [InlineData("MyAdminException", "Remote server encountered exception: Invalid Product ID", false)]
        [InlineData("MyAdminException", "Remote server encountered exception: Promo Code X is not valid for account ERP01", false)]
        [InlineData("InvalidDataException", "Remote server encountered exception", true)]
        [InlineData("SqlException", "Error provisioning devices", false)]
        public void IsMyAdminBusinessRejection_IsFalseForAMyAdminExceptionReportingAFailureBehindMyAdmin(string type, string message, bool expected)
        {
            Assert.Equal(expected, MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection($"WebServerInvoker exception in a call to 'ProvisionDeviceToAccount': '{type} {type}: {type}: {message}'"));
        }

        // MyAdmin's verdict on the promo code, which a single-device provisioning gives after MyAdmin has created the device.
        [Theory]
        [InlineData("MyAdminException", "Promo Code SPRING25 is not valid for account ERP01", true)]
        [InlineData("MyAdminException", "ERP Account is invalid", false)]
        [InlineData("MyAdminException", "Remote server encountered exception: Promo Code X is not valid for account ERP01", false)]
        [InlineData("InvalidDataException", "Promo Code SPRING25 is not valid for account ERP01", false)]
        public void IsMyAdminPromoCodeVerdict_IsTrueOnlyForMyAdminsPromoCodeVerdict(string type, string message, bool expected)
        {
            Assert.Equal(expected, MyAdminAPIResilienceHelper.IsMyAdminPromoCodeVerdict($"WebServerInvoker exception in a call to 'ProvisionDeviceToAccount': '{type} {type}: {type}: {message}'"));
        }

        [Fact]
        public void IsMyAdminPromoCodeVerdict_IsFalseForAMessageWhoseTypeCantBeRead()
        {
            Assert.False(MyAdminAPIResilienceHelper.IsMyAdminPromoCodeVerdict("Promo Code SPRING25 is not valid for account ERP01"));
            Assert.False(MyAdminAPIResilienceHelper.IsMyAdminPromoCodeVerdict(null));
        }

        // MyAdmin's SecurityException "Unauthorized" comes after it has set up billing for the device it created: never a
        // verdict. Its session and permission checks' SecurityExceptions, with other messages, stay verdicts.
        [Theory]
        [InlineData("Unauthorized", false)]
        [InlineData("Unauthorized ERP", true)]
        [InlineData("Access Violation - User not authorized for this operation", true)]
        [InlineData("Invalid ApiKey Roles", true)]
        public void IsMyAdminBusinessRejection_IsFalseForASecurityExceptionOnlyWhenItsMessageIsExactlyUnauthorized(string message, bool expected)
        {
            Assert.Equal(expected, MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection($"WebServerInvoker exception in a call to 'ProvisionDeviceToAccount': 'SecurityException SecurityException: SecurityException: {message}'"));
        }

        // MyAdmin's sandbox refuses a provisioning method before it provisions anything.
        [Theory]
        [InlineData("ProvisionDevicesBulk is not supported in the sandbox environment.", true)]
        [InlineData("Specified method is not supported.", false)]
        public void IsMyAdminBusinessRejection_IsTrueForANotSupportedExceptionOnlyForMyAdminsSandboxAnswer(string message, bool expected)
        {
            Assert.Equal(expected, MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection($"WebServerInvoker exception in a call to 'ProvisionDevicesBulk': 'NotSupportedException NotSupportedException: NotSupportedException: {message}'"));
        }

        // The session expiry is read from the type MyAdmin named, which the provisioning policy re-logs in for and sends again.
        [Fact]
        public async Task AnAnswerOfAnotherTypeMentioningSessionExpiredException_IsNotASessionExpiry_AndIsNotSentAgain()
        {
            var answer = Answer("MyAdminException", "Remote server encountered exception: SessionExpiredException from the gateway");
            var (exception, attempts, reauthentications) = await ExecuteUnderTheProvisioningPolicyAsync(answer);

            Assert.Same(answer, exception);
            Assert.Equal(1, attempts);
            Assert.Equal(0, reauthentications);
        }

        [Fact]
        public async Task ASessionExpiredAnswer_IsASessionExpiry_AndIsSentAgainAfterALogin()
        {
            var (exception, attempts, reauthentications) = await ExecuteUnderTheProvisioningPolicyAsync(Build(Shape.SessionExpiredAnswer));

            Assert.Null(exception);
            Assert.Equal(2, attempts);
            Assert.Equal(1, reauthentications);
        }

        // Runs an action that fails with the given exception once, then succeeds, under the provisioning policy.
        static async Task<(Exception Exception, int Attempts, int Reauthentications)> ExecuteUnderTheProvisioningPolicyAsync(Exception firstFailure)
        {
            var attempts = 0;
            var reauthentications = 0;
            var policy = MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminProvisioningCalls<Exception>(
                new MyAdminExceptionHelper(),
                LogManager.GetCurrentClassLogger(),
                _ =>
                {
                    reauthentications++;
                    return Task.CompletedTask;
                });

            var exception = await Record.ExceptionAsync(() => policy.ExecuteAsync(_ =>
            {
                attempts++;
                return attempts == 1 ? Task.FromException(firstFailure) : Task.CompletedTask;
            }, MyAdminAPIResilienceHelper.CreateContextWithMethodName("ProvisionDevicesBulk")));

            return (exception, attempts, reauthentications);
        }
    }
}
