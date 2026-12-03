using System;
using Xunit;
using MyGeotabAPIAdapter.Helpers;
using System.Globalization;

namespace MyGeotabAPIAdapter.Tests
{
    public class DateTimeRange1FallsWithinDateTimeRange2TestData : TheoryData<DateTime, DateTime, DateTime, DateTime, bool>
    {
        public DateTimeRange1FallsWithinDateTimeRange2TestData()
        {
            // Range 1 falls within Range 2.
            Add(DateTime.Now.AddMinutes(2), DateTime.Now.AddMinutes(3), DateTime.Now.AddMinutes(1), DateTime.Now.AddMinutes(4), true);
            // Range 1 falls before Range 2.
            Add(DateTime.Now.AddMinutes(1), DateTime.Now.AddMinutes(2), DateTime.Now.AddMinutes(3), DateTime.Now.AddMinutes(4), false);
            // Range 1 falls after Range 2.
            Add(DateTime.Now.AddMinutes(3), DateTime.Now.AddMinutes(4), DateTime.Now.AddMinutes(1), DateTime.Now.AddMinutes(2), false);
            // Range 1 overlaps Range 2.
            Add(DateTime.Now.AddMinutes(1), DateTime.Now.AddMinutes(3), DateTime.Now.AddMinutes(2), DateTime.Now.AddMinutes(4), false);
        }
    }

    public class DateTimeRange1FallsWithinDateTimeRange2TestData_BadData : TheoryData<DateTime, DateTime, DateTime, DateTime>
    {
        public DateTimeRange1FallsWithinDateTimeRange2TestData_BadData()
        {
            // Range 1 min DateTime > Range 1 max DateTime.
            Add(DateTime.Now.AddMinutes(2), DateTime.Now.AddMinutes(1), DateTime.Now.AddMinutes(3), DateTime.Now.AddMinutes(4));
            // Range 2 min DateTime > Range 2 max DateTime.
            Add(DateTime.Now.AddMinutes(2), DateTime.Now.AddMinutes(3), DateTime.Now.AddMinutes(4), DateTime.Now.AddMinutes(1));
        }
    }

    public class DateTimeRangeIsValidTestData : TheoryData<DateTime?, DateTime?, bool>
    {
        public DateTimeRangeIsValidTestData()
        {
            // Valid range.
            Add(DateTime.Now, DateTime.Now.AddMinutes(2), true);
            // Min DateTime null.
            Add(null, DateTime.Now.AddMinutes(2), false);
            // Max DateTime null.
            Add(DateTime.Now, null, false);
            // Min DateTime > max DateTime.
            Add(DateTime.Now.AddMinutes(2), DateTime.Now, false);
        }
    }

    public class GetTimeSpanToNextDailyStartTimeUTCTestData : TheoryData<DateTime, int, TimeSpan>
    {
        public GetTimeSpanToNextDailyStartTimeUTCTestData()
        {
            // Previous day's scheduled run time has completed, but the current day's has not started. Return the timespan between now and the current day's scheduled start time. Return 1 hour.
            var currentDateTimeUTC = DateTime.UtcNow;
            var runTimeAfterStartSeconds = 3600; // 1-hour run time window.
            var dailyStartTimeUTC = currentDateTimeUTC.AddHours(1);
            var expectedTimeSpan = new TimeSpan(1, 0, 0);
            Add(dailyStartTimeUTC, runTimeAfterStartSeconds, expectedTimeSpan);

            // Current day's scheduled run time has completed. Return the timespan between now and the next day's scheduled start time. Return 23 hours.
            dailyStartTimeUTC = currentDateTimeUTC.AddHours(-1);
            expectedTimeSpan = new TimeSpan(23, 0, 0);
            Add(dailyStartTimeUTC, runTimeAfterStartSeconds, expectedTimeSpan);

            // Previous or current day's scheduled run time has NOT completed. Return 0.
            runTimeAfterStartSeconds = 21600; // 6-hour run time window.
            dailyStartTimeUTC = currentDateTimeUTC.AddHours(-2);
            expectedTimeSpan = new TimeSpan(0);
            Add(dailyStartTimeUTC, runTimeAfterStartSeconds, expectedTimeSpan);
        }
    }

    public class GetTimeSpanToNextDailyStartTimeUTCTestData_BadData : TheoryData<DateTime, int, string>
    {
        public GetTimeSpanToNextDailyStartTimeUTCTestData_BadData()
        {
            // Each case sits one second outside its limit and also supplies text the exception message must contain (the limit and its value). While each guard has its own message, a case can then only pass on the guard it is meant to test, with the limit it is meant to have.

            // Previous or current day's scheduled run time has NOT completed, but runTimeAfterStartSeconds < MinRunTimeAfterStartSeconds (0)
            var currentDateTimeUTC = DateTime.UtcNow;
            var runTimeAfterStartSeconds = -1;
            var dailyStartTimeUTC = currentDateTimeUTC.AddHours(-1);
            Add(dailyStartTimeUTC, runTimeAfterStartSeconds, "minimum allowed value of '0'");

            // Previous or current day's scheduled run time has NOT completed, but runTimeAfterStartSeconds > MaxRunTimeAfterStartSeconds (86400)
            currentDateTimeUTC = DateTime.UtcNow;
            runTimeAfterStartSeconds = 86401;
            dailyStartTimeUTC = currentDateTimeUTC.AddHours(-1);
            Add(dailyStartTimeUTC, runTimeAfterStartSeconds, "maximum allowed value of '86400'");
        }
    }

    public class GetTimeSpanToNextDailyStartTimeUTCTestData_BoundaryData : TheoryData<DateTime, int>
    {
        public GetTimeSpanToNextDailyStartTimeUTCTestData_BoundaryData()
        {
            // runTimeAfterStartSeconds = MinRunTimeAfterStartSeconds (0). Allowed.
            var currentDateTimeUTC = DateTime.UtcNow;
            var runTimeAfterStartSeconds = 0;
            var dailyStartTimeUTC = currentDateTimeUTC.AddHours(-1);
            Add(dailyStartTimeUTC, runTimeAfterStartSeconds);

            // runTimeAfterStartSeconds = MaxRunTimeAfterStartSeconds (86400). Allowed.
            runTimeAfterStartSeconds = 86400;
            Add(dailyStartTimeUTC, runTimeAfterStartSeconds);
        }
    }

    public class TimeIntervalHasElapsedTestData : TheoryData<TimeSpan, DateTimeIntervalType, int, bool>
    {
        public TimeIntervalHasElapsedTestData()
        {
            // Each case supplies how long ago its interval started, not an absolute start time. The test works out the start time when it runs: this data is built at test discovery, and an absolute start time would let a slow run reach a "not elapsed" case after its interval has passed.

            // Elapsed - milliseconds
            Add(TimeSpan.FromMilliseconds(10000), DateTimeIntervalType.Milliseconds, 1, true);
            // Not elapsed - milliseconds
            Add(TimeSpan.FromMilliseconds(1000), DateTimeIntervalType.Milliseconds, 50000, false);

            // Elapsed - seconds
            Add(TimeSpan.FromSeconds(10), DateTimeIntervalType.Seconds, 5, true);
            // Not elapsed - seconds
            Add(TimeSpan.FromSeconds(1), DateTimeIntervalType.Seconds, 30, false);

            // Elapsed - minutes
            Add(TimeSpan.FromMinutes(10), DateTimeIntervalType.Minutes, 5, true);
            // Not elapsed - minutes
            Add(TimeSpan.FromMinutes(2), DateTimeIntervalType.Minutes, 10, false);

            // Elapsed - hours
            Add(TimeSpan.FromHours(10), DateTimeIntervalType.Hours, 5, true);
            // Not elapsed - hours
            Add(TimeSpan.FromHours(2), DateTimeIntervalType.Hours, 5, false);

            // Elapsed - days
            Add(TimeSpan.FromDays(10), DateTimeIntervalType.Days, 5, true);
            // Not elapsed - days
            Add(TimeSpan.FromDays(2), DateTimeIntervalType.Days, 5, false);
        }
    }

    public class TestData_RoundDateTimeToNearestMillisecond_AllPossibilities : TheoryData<DateTime, DateTime>
    {
        public TestData_RoundDateTimeToNearestMillisecond_AllPossibilities()
        {
            string dateTimeString, formatString;
            formatString = "yyyy-MM-dd HH:mm:ss.fffffff";
            CultureInfo formatProvider = CultureInfo.InvariantCulture;

            dateTimeString = "2023-02-10 12:34:56.6665001";
            DateTime inputDateTime = DateTime.ParseExact(dateTimeString, formatString, formatProvider);
            DateTime expectedOutputDateTime = new DateTime(2023, 02, 10, 12, 34, 56, 667);
            Add(inputDateTime, expectedOutputDateTime);

            dateTimeString = "2023-02-10 12:34:56.6665000";
            inputDateTime = DateTime.ParseExact(dateTimeString, formatString, formatProvider);
            expectedOutputDateTime = new DateTime(2023, 02, 10, 12, 34, 56, 666);
            Add(inputDateTime, expectedOutputDateTime);

            dateTimeString = "2023-02-10 12:34:56.6664999";
            inputDateTime = DateTime.ParseExact(dateTimeString, formatString, formatProvider);
            expectedOutputDateTime = new DateTime(2023, 02, 10, 12, 34, 56, 666);
            Add(inputDateTime, expectedOutputDateTime);
        }
    }

    public class DateTimeHelperTests
    {
        [Theory]
        [ClassData(typeof(DateTimeRange1FallsWithinDateTimeRange2TestData))]
        public void DateTimeRange1FallsWithinDateTimeRange2(DateTime range1MinDateTime, DateTime range1MaxDateTime, DateTime range2MinDateTime, DateTime range2MaxDateTime, bool expected)
        {
            var dateTimeHelper = new DateTimeHelper();
            var result = dateTimeHelper.DateTimeRange1FallsWithinDateTimeRange2(range1MinDateTime, range1MaxDateTime, range2MinDateTime, range2MaxDateTime);
            Assert.Equal(expected, result);
        }

        [Theory]
        [ClassData(typeof(DateTimeRange1FallsWithinDateTimeRange2TestData_BadData))]
        public void DateTimeRange1FallsWithinDateTimeRange2_Exceptions(DateTime range1MinDateTime, DateTime range1MaxDateTime, DateTime range2MinDateTime, DateTime range2MaxDateTime)
        {
            var dateTimeHelper = new DateTimeHelper();
            Assert.Throws<ArgumentException>(() => dateTimeHelper.DateTimeRange1FallsWithinDateTimeRange2(range1MinDateTime, range1MaxDateTime, range2MinDateTime, range2MaxDateTime));
        }

        [Theory]
        [ClassData(typeof(DateTimeRangeIsValidTestData))]
        public void DateTimeRangeIsValid(DateTime? minDateTime, DateTime? maxDateTime, bool expected)
        {
            var dateTimeHelper = new DateTimeHelper();
            var result = dateTimeHelper.DateTimeRangeIsValid(minDateTime, maxDateTime);
            Assert.Equal(expected, result);
        }

        //[Theory]
        //[ClassData(typeof(GetTimeSpanToNextDailyStartTimeUTCTestData))]
        //public void GetTimeSpanToNextDailyStartTimeUTC(DateTime dailyStartTimeUTC, int runTimeAfterStartSeconds, TimeSpan expected)
        //{
        //    var dateTimeHelper = new DateTimeHelper();
        //    var result = dateTimeHelper.GetTimeSpanToNextDailyStartTimeUTC(dailyStartTimeUTC, runTimeAfterStartSeconds);
        //    var low = expected.Subtract(TimeSpan.FromSeconds(1));
        //    var high = expected.Add(TimeSpan.FromSeconds(1));
        //    Assert.InRange(result, low, high);
        //}

        [Theory]
        [ClassData(typeof(GetTimeSpanToNextDailyStartTimeUTCTestData_BadData))]
        public void GetTimeSpanToNextDailyStartTimeUTC_Exceptions(DateTime dailyStartTimeUTC, int runTimeAfterStartSeconds, string expectedMessageFragment)
        {
            var dateTimeHelper = new DateTimeHelper();
            var exception = Assert.Throws<ArgumentException>(() => dateTimeHelper.GetTimeSpanToNextDailyStartTimeUTC(dailyStartTimeUTC, runTimeAfterStartSeconds));
            Assert.Contains(expectedMessageFragment, exception.Message, StringComparison.Ordinal);
        }

        [Theory]
        [ClassData(typeof(GetTimeSpanToNextDailyStartTimeUTCTestData_BoundaryData))]
        public void GetTimeSpanToNextDailyStartTimeUTC_Boundaries(DateTime dailyStartTimeUTC, int runTimeAfterStartSeconds)
        {
            var dateTimeHelper = new DateTimeHelper();
            var exception = Record.Exception(() => dateTimeHelper.GetTimeSpanToNextDailyStartTimeUTC(dailyStartTimeUTC, runTimeAfterStartSeconds));
            Assert.Null(exception);
        }

        [Theory]
        [ClassData(typeof(TestData_RoundDateTimeToNearestMillisecond_AllPossibilities))]
        public void RoundDateTimeToNearestMillisecond_AllPossibilities(DateTime inputDateTimeUtc, DateTime expected)
        {
            var dateTimeHelper = new DateTimeHelper();
            var result = dateTimeHelper.RoundDateTimeToNearestMillisecond(inputDateTimeUtc);
            Assert.Equal(expected, result);
        }

        [Theory]
        [ClassData(typeof(TimeIntervalHasElapsedTestData))]
        public void TimeIntervalHasElapsed(TimeSpan timeSinceStart, DateTimeIntervalType dateTimeIntervalType, int interval, bool expected)
        {
            var startTimeUtc = DateTime.UtcNow - timeSinceStart;
            var dateTimeHelper = new DateTimeHelper();
            var result = dateTimeHelper.TimeIntervalHasElapsed(startTimeUtc, dateTimeIntervalType, interval);
            Assert.Equal(expected, result);
        }
    }
}
