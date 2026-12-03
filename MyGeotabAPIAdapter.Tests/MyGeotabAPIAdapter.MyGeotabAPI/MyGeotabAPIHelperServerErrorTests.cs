using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.Web;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.MyGeotabAPI;
using System;
using System.Net;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how the <see cref="MyGeotabAPIHelper"/> handles an error that the MyGeotab server returns in reply to a
    /// call. The calls go through the real MyGeotab API client, which receives the server's JSON-RPC error response from a
    /// <see cref="FakeMyGeotabServer"/>, so the exception the helper sees is the one the client really throws. A duplicate (for
    /// example, adding a device whose serial number already exists) will fail again on every attempt, so it must reach the
    /// caller at once and as itself, rather than being retried for hours or reported as a loss of connectivity. So must the
    /// server's rejection of a request as invalid (an ArgumentException, or an ArgumentNullException or
    /// ArgumentOutOfRangeException, or a server error type such as InvalidEnumArgumentException that the client names in the
    /// message of an exception of its own), whichever method made the call. Other errors keep their existing treatment.
    /// </summary>
    public class MyGeotabAPIHelperServerErrorTests
    {
        // The type and message with which a MyGeotab server rejected the addition of a device whose serial number already
        // existed in the database, as checked against a live server; the MyGeotab API client throws it as a
        // DuplicateException.
        const string DuplicateErrorType = "DuplicateException";
        const string DuplicateErrorMessage = "Duplicate Data";

        [Fact(Timeout = 60000)]
        public async Task AddAsync_ServerReportsDuplicate_ThrowsDuplicateExceptionWithoutRetrying()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Add", FakeMyGeotabServer.Error(DuplicateErrorType, DuplicateErrorMessage));
            var helper = server.CreateHelper();

            var addition = helper.AddAsync(Device.FromSerialNumber("G9A000000000"), cancellationToken: TestContext.Current.CancellationToken);

            var exception = await Record.ExceptionAsync(() => addition.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            Assert.False(exception is TimeoutException, $"AddAsync was still running after 5 seconds and {server.RequestCount} MyGeotab request(s): the duplicate is being retried.");
            Assert.IsType<DuplicateException>(exception);
            Assert.Equal(1, server.RequestCount);
        }

        [Fact(Timeout = 60000)]
        public async Task SetAsync_ServerReportsDuplicate_ThrowsDuplicateExceptionWithoutRetrying()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Set", FakeMyGeotabServer.Error(DuplicateErrorType, DuplicateErrorMessage));
            var helper = server.CreateHelper();

            var update = helper.SetAsync(new Device { Id = Id.Create("b1"), Name = "Duplicate name" }, cancellationToken: TestContext.Current.CancellationToken);

            var exception = await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            Assert.False(exception is TimeoutException, $"SetAsync was still running after 5 seconds and {server.RequestCount} MyGeotab request(s): the duplicate is being retried.");
            Assert.IsType<DuplicateException>(exception);
            Assert.Equal(1, server.RequestCount);
        }

        [Fact(Timeout = 60000)]
        public async Task AddAsync_ServerReportsOverLimitThenSucceeds_RetriesAndReturnsTheId()
        {
            // Errors other than a duplicate are still retried (the first retry after 1 second).
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Add",
                FakeMyGeotabServer.Error("OverLimitException", "API calls quota exceeded. Maximum admitted 10 per 1m."),
                FakeMyGeotabServer.Result("\"b1\""));
            var helper = server.CreateHelper();

            var id = await helper.AddAsync(Device.FromSerialNumber("G9A000000001"), cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

            Assert.Equal("b1", id.ToString());
            Assert.Equal(2, server.RequestCount);
        }

        [Fact(Timeout = 60000)]
        public async Task AddAsync_ServerReportsDbUnavailable_ThrowsMyGeotabConnectionExceptionWithoutRetrying()
        {
            // An outage is still left to the connectivity-restoration logic: not retried here, and reported as a loss of
            // connectivity.
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Add", FakeMyGeotabServer.Error("DbUnavailableException", "Database 'database' is unavailable."));
            var helper = server.CreateHelper();

            var addition = helper.AddAsync(Device.FromSerialNumber("G9A000000002"), cancellationToken: TestContext.Current.CancellationToken);

            var exception = await Record.ExceptionAsync(() => addition.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            Assert.False(exception is TimeoutException, $"AddAsync was still running after 5 seconds and {server.RequestCount} MyGeotab request(s).");
            Assert.IsType<MyGeotabConnectionException>(exception);
            Assert.Equal(1, server.RequestCount);
        }

        [Fact(Timeout = 60000)]
        public async Task SetAsync_ServerReportsDbUnavailable_ThrowsMyGeotabConnectionExceptionWithoutRetrying()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Set", FakeMyGeotabServer.Error("DbUnavailableException", "Database 'database' is unavailable."));
            var helper = server.CreateHelper();

            var update = helper.SetAsync(new Device { Id = Id.Create("b1"), Name = "Device" }, cancellationToken: TestContext.Current.CancellationToken);

            var exception = await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            Assert.False(exception is TimeoutException, $"SetAsync was still running after 5 seconds and {server.RequestCount} MyGeotab request(s).");
            Assert.IsType<MyGeotabConnectionException>(exception);
            Assert.Equal(1, server.RequestCount);
        }

        [Theory(Timeout = 60000)]
        [InlineData("Get", "Get")]
        [InlineData("GetFeedFromVersion", "GetFeed")]
        [InlineData("GetFeedFromDate", "GetFeed")]
        [InlineData("Add", "Add")]
        [InlineData("Set", "Set")]
        [InlineData("GetVersionInformation", "GetVersionInformation")]
        public async Task Call_ServerReportsArgumentException_ThrowsItAsItselfWithoutRetrying(string methodFamily, string requestMethod)
        {
            // A request the server rejects as invalid fails the same way on every attempt, and is not a loss of connectivity.
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply(requestMethod, FakeMyGeotabServer.Error("ArgumentException", "Invalid search."));
            var helper = server.CreateHelper();

            var exception = await Record.ExceptionAsync(() => CallAsync(helper, methodFamily).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            Assert.False(exception is TimeoutException, $"The call was still running after 5 seconds and {server.RequestCount} MyGeotab request(s): the error is being retried.");
            Assert.IsType<ArgumentException>(exception);
            Assert.Contains("Invalid search.", exception.Message);
            Assert.Equal(1, server.RequestCount);
        }

        [Theory(Timeout = 60000)]
        [InlineData("ArgumentNullException", typeof(ArgumentNullException))]
        [InlineData("ArgumentOutOfRangeException", typeof(ArgumentOutOfRangeException))]
        public async Task GetAsync_ServerReportsAnArgumentExceptionSubtype_ThrowsItAsItselfWithoutRetrying(string errorType, Type expectedExceptionType)
        {
            // Their messages lack the text "ArgumentException", so a check of the message missed them and they were retried.
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Get", FakeMyGeotabServer.Error(errorType, "Value is not valid."));
            var helper = server.CreateHelper();

            var exception = await Record.ExceptionAsync(() => helper.GetAsync<Device>(new DeviceSearch(), cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            Assert.False(exception is TimeoutException, $"GetAsync was still running after 5 seconds and {server.RequestCount} MyGeotab request(s): the error is being retried.");
            Assert.IsType(expectedExceptionType, exception);
            Assert.Equal(1, server.RequestCount);
        }

        [Fact(Timeout = 60000)]
        public async Task GetAsync_ServerReportsAnUnmappedArgumentExceptionType_ThrowsItAsItselfWithoutRetrying()
        {
            // The MyGeotab API client maps no exception type of its own to this server error type, so it throws a
            // WebServerInvokerJsonException that names the server's type in its message. It is a rejection of the request as
            // invalid all the same.
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Get", FakeMyGeotabServer.Error("InvalidEnumArgumentException", "bad enum."));
            var helper = server.CreateHelper();

            var exception = await Record.ExceptionAsync(() => helper.GetAsync<Device>(new DeviceSearch(), cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            Assert.False(exception is TimeoutException, $"GetAsync was still running after 5 seconds and {server.RequestCount} MyGeotab request(s): the error is being retried.");
            Assert.IsType<WebServerInvokerJsonException>(exception);
            Assert.Contains("InvalidEnumArgumentException bad enum.", exception.Message);
            Assert.Equal(1, server.RequestCount);
        }

        [Fact(Timeout = 60000)]
        public async Task GetAsync_HttpErrorPageNamesArgumentException_ThrowsMyGeotabConnectionExceptionWithoutRetrying()
        {
            // The MyGeotab API client throws an HTTP error as an exception whose message is the response body. An error page
            // that mentions ArgumentException is not the server's rejection of the request as invalid: it stays a loss of
            // connectivity, and, as its message names ArgumentException, it is not retried.
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Get", FakeMyGeotabServer.HttpError(HttpStatusCode.BadGateway, "<html><body>Bad Gateway ArgumentException</body></html>"));
            var helper = server.CreateHelper();

            var exception = await Record.ExceptionAsync(() => helper.GetAsync<Device>(new DeviceSearch(), cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            Assert.False(exception is TimeoutException, $"GetAsync was still running after 5 seconds and {server.RequestCount} MyGeotab request(s).");
            Assert.IsType<MyGeotabConnectionException>(exception);
            Assert.Equal(1, server.RequestCount);
        }

        [Fact(Timeout = 60000)]
        public async Task GetAsync_ServerReportsDbUnavailableNamingArgumentException_ThrowsMyGeotabConnectionExceptionWithoutRetrying()
        {
            // An outage whose message happens to contain the word ArgumentException is still an outage.
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Get", FakeMyGeotabServer.Error("DbUnavailableException", "Database unavailable: ArgumentException in pool."));
            var helper = server.CreateHelper();

            var exception = await Record.ExceptionAsync(() => helper.GetAsync<Device>(new DeviceSearch(), cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            Assert.False(exception is TimeoutException, $"GetAsync was still running after 5 seconds and {server.RequestCount} MyGeotab request(s).");
            Assert.IsType<MyGeotabConnectionException>(exception);
            Assert.Equal(1, server.RequestCount);
        }

        [Fact(Timeout = 60000)]
        public async Task GetAsync_ServerReportsDbUnavailable_ThrowsMyGeotabConnectionExceptionWithoutRetrying()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Get", FakeMyGeotabServer.Error("DbUnavailableException", "Database 'database' is unavailable."));
            var helper = server.CreateHelper();

            var exception = await Record.ExceptionAsync(() => helper.GetAsync<Device>(new DeviceSearch(), cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            Assert.False(exception is TimeoutException, $"GetAsync was still running after 5 seconds and {server.RequestCount} MyGeotab request(s).");
            Assert.IsType<MyGeotabConnectionException>(exception);
            Assert.Equal(1, server.RequestCount);
        }

        static Task CallAsync(MyGeotabAPIHelper helper, string methodFamily) => methodFamily switch
        {
            "Get" => helper.GetAsync<Device>(new DeviceSearch()),
            "GetFeedFromVersion" => helper.GetFeedAsync<Device>((long?)0, MyGeotabAPIHelper.GetFeedResultLimitDeviceConst),
            "GetFeedFromDate" => helper.GetFeedAsync<Device>((DateTime?)DateTime.UtcNow, MyGeotabAPIHelper.GetFeedResultLimitDeviceConst),
            "Add" => helper.AddAsync(Device.FromSerialNumber("G9A000000003")),
            "Set" => helper.SetAsync(new Device { Id = Id.Create("b1"), Name = "Device" }),
            "GetVersionInformation" => helper.GetVersionInformationAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(methodFamily), methodFamily, null)
        };
    }
}
