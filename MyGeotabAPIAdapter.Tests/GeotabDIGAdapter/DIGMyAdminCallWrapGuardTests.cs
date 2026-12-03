using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards the Geotab DIG Adapter's pausing services against a call to MyAdmin made outside their awaiter. A service in
    /// the middle of such a call (the MyAdmin API helper's retries can go on for a long time) counts as paused for database
    /// maintenance only if the call runs through <c>awaiter.WaitForMyAdminCallAsync</c>; otherwise maintenance waits for the
    /// service until its time limit. So in every service file (GeotabDIGAdapter/Services/*.cs) other than the named
    /// exclusions, each <c>...Async</c> call on <c>myAdminAPIHelper</c> must sit inside the argument list of an
    /// <c>awaiter.WaitForMyAdminCallAsync(</c> call. A read of one of the helper's properties, such as <c>LoginFailure</c>,
    /// is not a call and is not checked. A new service file is checked unless it is added to the exclusions. The other way
    /// round, the services that don't pause, and the database maintenance service, must make no MyAdmin call wait and use
    /// no MyAdmin write gate at all, since the hold would be wrong there.
    /// <para>
    /// The same holds for a call to the DIG API, whose helper retries a failing call for a long time too: in the same
    /// service files, each <c>...Async</c> call on <c>digAPIHelper</c> must sit inside the argument list of an
    /// <c>awaiter.WaitForDIGCallAsync(</c> call, and the excluded services must make no DIG call wait. The Orchestrator's
    /// logins to the DIG API are not checked: it does not pause.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Limits: this is a textual scan of the source, with comments and literals blanked, not a semantic one.
    /// <list type="bullet">
    /// <item>It recognises the calls by the field names <c>myAdminAPIHelper</c> and <c>digAPIHelper</c>. A call through a differently named variable is
    /// not seen; the pinned count of wrapped calls catches a call the scan stops recognising, not a new one it never
    /// recognised.</item>
    /// <item>It checks that a call is written inside the wrap's argument list, not that the wrap is awaited, nor that it is
    /// given the service's stop token.</item>
    /// <item>Interpolated strings are blanked whole, holes included: a call written inside a hole is not seen.</item>
    /// </list>
    /// </remarks>
    public class DIGMyAdminCallWrapGuardTests
    {
        const string NotPausing = "it does not take part in the pause for database maintenance, so holding it after a call would be wrong";
        const string RunsMaintenance = "it runs database maintenance and asks the other services to pause; it never pauses itself, and a hold after a call would wait for its own maintenance to end";

        /// <summary>
        /// The service files not checked, with the reason. Each must hold no MyAdmin call wait and no use of the write gate,
        /// so that the exclusion can't outlive its reason. The files excluded as not pausing must be the services that
        /// Program.cs sets not to pause for database maintenance, so that the two lists can't drift apart.
        /// </summary>
        static readonly (string File, string Reason)[] ExcludedServices =
        [
            ("Orchestrator.cs", NotPausing),
            ("DatabaseMaintenanceService.cs", RunsMaintenance),
        ];

        // How many wrapped calls the checked services make: the DIG readiness service's look-up of device database names, and
        // the provisioning service's provisioning call. Pinned, so that a call the scan stops recognising fails the test
        // instead of going unchecked: when you add or remove one, check that it is wrapped and update this.
        const int ExpectedWrappedCallCount = 2;

        // How many wrapped calls to the DIG API the checked services make: the telemetry service's post of records, and the
        // invalid record retrieval service's retrieval. Pinned for the same reason.
        const int ExpectedWrappedDIGCallCount = 2;

        // A call on the MyAdmin API helper, up to its opening parenthesis, or the opening angle bracket of its type arguments.
        static readonly Regex HelperCall = new(@"\bmyAdminAPIHelper\s*\.\s*\w+Async\s*[<(]", RegexOptions.Compiled);

        // The wrap: the service's awaiter's MyAdmin call wait, with any type arguments, up to its opening parenthesis.
        static readonly Regex Wrap = new(@"\bawaiter\s*\.\s*WaitForMyAdminCallAsync\s*(?:<[^;{}]*?>\s*)?\(", RegexOptions.Compiled);

        // A call on the DIG API helper, as for the MyAdmin API helper.
        static readonly Regex DIGHelperCall = new(@"\bdigAPIHelper\s*\.\s*\w+Async\s*[<(]", RegexOptions.Compiled);

        // The wrap for a call to the DIG API: the service's awaiter's DIG call wait.
        static readonly Regex DIGWrap = new(@"\bawaiter\s*\.\s*WaitForDIGCallAsync\s*(?:<[^;{}]*?>\s*)?\(", RegexOptions.Compiled);

        // Any MyAdmin or DIG call wait, or the write gate, whatever it is called on: none may appear in a service where a hold
        // would be wrong.
        static readonly Regex AnyCallWaitOrGate = new(@"\b(?:WaitForMyAdminCallAsync|WaitForDIGCallAsync|WriteDuringMyAdminCallAsync)\s*(?:<[^;{}]*?>\s*)?\(", RegexOptions.Compiled);

        // In Program.cs, the condition under which a service is set not to pause for database maintenance.
        static readonly Regex NotPausingCondition = new(@"\bif\s*\((?<condition>[^{};]*)\)\s*\{\s*options\s*\.\s*PauseForDatabaseMaintenance\s*=\s*false\s*;", RegexOptions.Compiled);

        // One test of that condition: the service is one named service.
        static readonly Regex NotPausingTest = new(@"\bserviceName\s*==\s*nameof\s*\(\s*(?<service>\w+)\s*\)", RegexOptions.Compiled);

        sealed record CallSite(string File, int Line, string Call, bool Wrapped)
        {
            public override string ToString() => $"{File}:{Line}: {Call}";
        }

        [Fact]
        public void EveryMyAdminCallInAPausingService_RunsThroughItsAwaiter()
        {
            var servicesDirectory = Path.Combine(FindRepositoryRoot(), "GeotabDIGAdapter", "Services");
            var files = Directory.EnumerateFiles(servicesDirectory, "*.cs")
                .Select(file => (File: Path.GetFileName(file), Source: File.ReadAllText(file)))
                .ToList();

            var missingExclusions = ExcludedServices.Where(exclusion => !files.Any(file => file.File == exclusion.File)).Select(exclusion => exclusion.File).ToList();
            Assert.True(missingExclusions.Count == 0, $"Excluded service files that no longer exist: {string.Join(", ", missingExclusions)}. Remove them from {nameof(ExcludedServices)}.");

            var waitsInServicesThatMustNotHold = files
                .Where(file => ExcludedServices.Any(exclusion => exclusion.File == file.File))
                .SelectMany(file =>
                {
                    var code = BlankCommentsAndLiterals(file.Source);
                    return AnyCallWaitOrGate.Matches(code).Select(match => $"{file.File}:{code.Take(match.Index).Count(character => character == '\n') + 1}");
                })
                .ToList();
            Assert.True(waitsInServicesThatMustNotHold.Count == 0, "A MyAdmin or DIG call wait counts the service as paused and holds it until database maintenance ends: wrong in a service that does not pause, and in the one that runs maintenance, which would wait for its own maintenance to end. Call MyAdmin or the DIG API there without it, and write without the gate:" + Environment.NewLine + string.Join(Environment.NewLine, waitsInServicesThatMustNotHold));

            var notPausingInProgram = ServicesSetNotToPause();
            var notPausingHere = ExcludedServices.Where(exclusion => exclusion.Reason == NotPausing).Select(exclusion => Path.GetFileNameWithoutExtension(exclusion.File)).ToList();
            Assert.True(notPausingInProgram.Order(StringComparer.Ordinal).SequenceEqual(notPausingHere.Order(StringComparer.Ordinal)), $"Program.cs sets these services not to pause for database maintenance: {string.Join(", ", notPausingInProgram)}; {nameof(ExcludedServices)} excludes these as not pausing: {string.Join(", ", notPausingHere)}. Make the two lists match.");

            var calls = files
                .Where(file => !ExcludedServices.Any(exclusion => exclusion.File == file.File))
                .SelectMany(file => FindCalls(file.File, file.Source))
                .ToList();

            var unwrapped = calls.Where(call => !call.Wrapped).ToList();
            Assert.True(unwrapped.Count == 0, "Each of these calls to MyAdmin must run through the service's awaiter (await awaiter.WaitForMyAdminCallAsync(() => <call>, stopToken)), so that the service counts as paused for database maintenance while the call goes on:" + Environment.NewLine + string.Join(Environment.NewLine, unwrapped));

            var wrapped = calls.Count(call => call.Wrapped);
            Assert.True(wrapped == ExpectedWrappedCallCount, $"The scan found {wrapped} wrapped calls to MyAdmin, not {ExpectedWrappedCallCount}. If one was added or removed, check that it is wrapped and update {nameof(ExpectedWrappedCallCount)}:" + Environment.NewLine + string.Join(Environment.NewLine, calls));
        }

        /// <summary>
        /// The scan itself, on a sample: it accepts wrapped calls, one written over two lines and one inside a lambda's body,
        /// and ignores decoys in a comment and a string and a property read that is not a call. It rejects a call taken out
        /// of its wrap, a call after the wrap's closing parenthesis, and a call inside another awaiter wait.
        /// </summary>
        [Fact]
        public void TheScan_AcceptsWrappedCalls_AndRejectsACallOutsideTheWrap()
        {
            const string source = """
                class DeviceProvisioningService
                {
                    async Task IterateAsync(CancellationToken stopToken)
                    {
                        // await myAdminAPIHelper.GetDeviceDatabaseNamesAsync(serialNumbers, 30, stopToken, stopToken);
                        logger.Info("myAdminAPIHelper.ProvisionDeviceToAccountAsync(device) (");
                        var names = await awaiter.WaitForMyAdminCallAsync(
                            () => myAdminAPIHelper.GetDeviceDatabaseNamesAsync(serialNumbers, 30, stopToken, stopToken), stopToken);
                        var result = await awaiter.WaitForMyAdminCallAsync(async () =>
                        {
                            var provisioned = await myAdminAPIHelper.ProvisionDeviceToAccountAsync(device, 30, stopToken, grace, hooks);
                            return provisioned;
                        }, stopToken, holdAfterFailure: true);
                        var failure = myAdminAPIHelper.LoginFailure;
                    }
                }
                """;

            var calls = FindCalls("DeviceProvisioningService.cs", source);
            Assert.Equal(2, calls.Count);
            Assert.All(calls, call => Assert.True(call.Wrapped, $"{call} was not seen as wrapped."));

            // Line by line, so that the sample's line breaks, which follow the file's, don't matter.
            var takenOutOfItsWrap = source
                .Replace("var names = await awaiter.WaitForMyAdminCallAsync(", "var names = await Task.FromResult(0);")
                .Replace("() => myAdminAPIHelper.GetDeviceDatabaseNamesAsync(serialNumbers, 30, stopToken, stopToken), stopToken);", "await myAdminAPIHelper.GetDeviceDatabaseNamesAsync(serialNumbers, 30, stopToken, stopToken);");
            var afterTheWrap = source.Replace(
                "var failure = myAdminAPIHelper.LoginFailure;",
                "await awaiter.WaitForMyAdminCallAsync(() => Task.FromResult(0), stopToken); await myAdminAPIHelper.GetDeviceDatabaseNamesAsync(serialNumbers, 30, stopToken, stopToken);");
            var inAnotherWait = source.Replace(
                "var failure = myAdminAPIHelper.LoginFailure;",
                "await awaiter.WaitForConfiguredIntervalAsync(myAdminAPIHelper.GetDeviceDatabaseNamesAsync(serialNumbers, 30, stopToken, stopToken), stopToken);");
            var mutants = new[] { takenOutOfItsWrap, afterTheWrap, inAnotherWait };
            Assert.All(mutants, mutant => Assert.NotEqual(source, mutant));
            Assert.All(mutants, mutant => Assert.Equal("myAdminAPIHelper.GetDeviceDatabaseNamesAsync", Assert.Single(FindCalls("DeviceProvisioningService.cs", mutant), call => !call.Wrapped).Call));
        }

        /// <summary>
        /// Every call to the DIG API in a pausing service runs through the service's awaiter's DIG call wait, as every call to
        /// MyAdmin runs through its MyAdmin call wait. The excluded services, and the check that they hold no call wait, are
        /// those of <see cref="EveryMyAdminCallInAPausingService_RunsThroughItsAwaiter"/>.
        /// </summary>
        [Fact]
        public void EveryDIGAPICallInAPausingService_RunsThroughItsAwaiter()
        {
            var servicesDirectory = Path.Combine(FindRepositoryRoot(), "GeotabDIGAdapter", "Services");
            var calls = Directory.EnumerateFiles(servicesDirectory, "*.cs")
                .Select(file => (File: Path.GetFileName(file), Source: File.ReadAllText(file)))
                .Where(file => !ExcludedServices.Any(exclusion => exclusion.File == file.File))
                .SelectMany(file => FindCalls(file.File, file.Source, DIGHelperCall, DIGWrap))
                .ToList();

            var unwrapped = calls.Where(call => !call.Wrapped).ToList();
            Assert.True(unwrapped.Count == 0, "Each of these calls to the DIG API must run through the service's awaiter (await awaiter.WaitForDIGCallAsync(() => <call>, stopToken)), so that the service counts as paused for database maintenance while the call goes on:" + Environment.NewLine + string.Join(Environment.NewLine, unwrapped));

            var wrapped = calls.Count(call => call.Wrapped);
            Assert.True(wrapped == ExpectedWrappedDIGCallCount, $"The scan found {wrapped} wrapped calls to the DIG API, not {ExpectedWrappedDIGCallCount}. If one was added or removed, check that it is wrapped and update {nameof(ExpectedWrappedDIGCallCount)}:" + Environment.NewLine + string.Join(Environment.NewLine, calls));
        }

        /// <summary>
        /// The scan for calls to the DIG API, on a sample: it accepts a wrapped call written over several lines and one inside a
        /// lambda's body, and rejects a call taken out of its wrap and a call inside the MyAdmin call wait.
        /// </summary>
        [Fact]
        public void TheDIGScan_AcceptsWrappedCalls_AndRejectsACallOutsideTheWrap()
        {
            const string source = """
                class TelemetryDataService
                {
                    async Task IterateAsync(CancellationToken stopToken)
                    {
                        // await digAPIHelper.GetInvalidRecordsAsync(key, 100, stopToken, stopToken);
                        var page = await awaiter.WaitForDIGCallAsync(() => digAPIHelper.GetInvalidRecordsAsync(
                            key, 100, stopToken, stopToken), stopToken, holdAfterFailure: false);
                        var posted = await awaiter.WaitForDIGCallAsync(async () =>
                        {
                            returned = await digAPIHelper.PostRecordsAsync(records, stopToken, grace);
                            return returned;
                        }, stopToken);
                        var authenticated = digAPIHelper.DIGAPIIsAuthenticated;
                    }
                }
                """;

            var calls = FindCalls("TelemetryDataService.cs", source, DIGHelperCall, DIGWrap);
            Assert.Equal(2, calls.Count);
            Assert.All(calls, call => Assert.True(call.Wrapped, $"{call} was not seen as wrapped."));

            var takenOutOfItsWrap = source.Replace(
                "returned = await digAPIHelper.PostRecordsAsync(records, stopToken, grace);",
                "await Task.Yield(); }, stopToken); returned = await digAPIHelper.PostRecordsAsync(records, stopToken, grace); await awaiter.WaitForDIGCallAsync(async () => {");
            var inTheMyAdminWait = source.Replace(
                "var authenticated = digAPIHelper.DIGAPIIsAuthenticated;",
                "await awaiter.WaitForMyAdminCallAsync(() => digAPIHelper.PostRecordsAsync(records, stopToken, grace), stopToken);");
            var mutants = new[] { takenOutOfItsWrap, inTheMyAdminWait };
            Assert.All(mutants, mutant => Assert.NotEqual(source, mutant));
            Assert.All(mutants, mutant => Assert.Equal("digAPIHelper.PostRecordsAsync", Assert.Single(FindCalls("TelemetryDataService.cs", mutant, DIGHelperCall, DIGWrap), call => !call.Wrapped).Call));
        }

        /// <summary>
        /// The calls to MyAdmin in the service file <paramref name="file"/>, each with its line and whether it is wrapped. A
        /// method's declaration is not a call.
        /// </summary>
        static List<CallSite> FindCalls(string file, string source) => FindCalls(file, source, HelperCall, Wrap);

        /// <summary>
        /// The calls that <paramref name="helperCallPattern"/> matches in the service file <paramref name="file"/>, each with its line
        /// and whether it sits inside the argument list of a wrap that <paramref name="wrapPattern"/> matches. A method's declaration
        /// is not a call.
        /// </summary>
        static List<CallSite> FindCalls(string file, string source, Regex helperCallPattern, Regex wrapPattern)
        {
            var code = BlankCommentsAndLiterals(source);
            var wraps = wrapPattern.Matches(code).Select(match => (Open: match.Index + match.Length - 1, Close: MatchingClose(code, match.Index + match.Length - 1))).ToList();

            var calls = new List<CallSite>();
            foreach (Match match in helperCallPattern.Matches(code))
            {
                var open = match.Index + match.Length - 1;
                if (code[open] == '(' && IsDeclaration(code, open))
                {
                    continue;
                }
                var call = Normalize(match.Value[..^1]);
                var line = code.Take(match.Index).Count(character => character == '\n') + 1;
                var wrapped = wraps.Any(wrap => wrap.Open < match.Index && match.Index < wrap.Close);
                calls.Add(new CallSite(file, line, call, wrapped));
            }
            return calls;
        }

        /// <summary>
        /// Whether the parenthesis at <paramref name="open"/> opens a method declaration's parameter list: one followed by a
        /// body or an expression body, as a call never is.
        /// </summary>
        static bool IsDeclaration(string code, int open)
        {
            var after = code[(MatchingClose(code, open) + 1)..].TrimStart();
            return after.StartsWith('{') || after.StartsWith("=>", StringComparison.Ordinal);
        }

        /// <summary>
        /// A piece of code with all whitespace removed, so that its layout doesn't matter.
        /// </summary>
        static string Normalize(string code) => Regex.Replace(code, @"\s+", "");

        /// <summary>
        /// The position of the parenthesis, bracket or brace that closes the one at <paramref name="open"/>.
        /// </summary>
        static int MatchingClose(string code, int open)
        {
            var depth = 0;
            for (var index = open; index < code.Length; index++)
            {
                switch (code[index])
                {
                    case '(':
                    case '[':
                    case '{':
                        depth++;
                        break;
                    case ')':
                    case ']':
                    case '}':
                        if (--depth == 0)
                        {
                            return index;
                        }
                        break;
                }
            }
            throw new InvalidOperationException($"The bracket at position {open} is not closed.");
        }

        static string FindRepositoryRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.sln")) && Directory.Exists(Path.Combine(directory.FullName, "GeotabDIGAdapter")))
                {
                    return directory.FullName;
                }
            }
            throw new InvalidOperationException($"No folder above '{AppContext.BaseDirectory}' holds MyGeotabAPIAdapter.sln and the GeotabDIGAdapter project.");
        }

        /// <summary>
        /// The services that the DIG Adapter's Program.cs sets not to pause for database maintenance: those named in the
        /// condition of the one statement that sets a service's <c>PauseForDatabaseMaintenance</c> to false. The condition
        /// must be a list of <c>serviceName == nameof(...)</c> tests joined by <c>||</c>, so that a change to its form fails the
        /// test rather than being misread.
        /// </summary>
        static List<string> ServicesSetNotToPause()
        {
            var code = BlankCommentsAndLiterals(File.ReadAllText(Path.Combine(FindRepositoryRoot(), "GeotabDIGAdapter", "Program.cs")));
            var assignments = Regex.Matches(code, @"\bPauseForDatabaseMaintenance\s*=\s*false\b").Count;
            var conditions = NotPausingCondition.Matches(code);
            Assert.True(assignments == 1 && conditions.Count == 1, $"Program.cs sets a service's PauseForDatabaseMaintenance to false {assignments} times, {conditions.Count} of them first in an if block, not once in one; update {nameof(ServicesSetNotToPause)} to read the services it sets not to pause.");

            var condition = conditions[0].Groups["condition"].Value;
            var rest = NotPausingTest.Replace(condition, "").Replace("||", "");
            var services = NotPausingTest.Matches(condition).Select(match => match.Groups["service"].Value).ToList();
            Assert.True(string.IsNullOrWhiteSpace(rest) && services.Count != 0, $"The condition under which Program.cs sets a service not to pause is not a list of serviceName == nameof(...) tests joined by ||: {Normalize(condition)}. Update {nameof(ServicesSetNotToPause)} to read it.");
            return services;
        }

        /// <summary>
        /// Returns <paramref name="source"/> with its comments, strings and character literals replaced by spaces, keeping
        /// every position and line break. Interpolated strings are blanked whole, holes included.
        /// </summary>
        static string BlankCommentsAndLiterals(string source)
        {
            var code = new StringBuilder(source);
            var index = 0;
            while (index < source.Length)
            {
                var character = source[index];
                var next = index + 1 < source.Length ? source[index + 1] : '\0';
                int end;
                if (character == '/' && next == '/')
                {
                    end = source.IndexOf('\n', index);
                    end = end < 0 ? source.Length : end;
                }
                else if (character == '/' && next == '*')
                {
                    end = source.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    end = end < 0 ? source.Length : end + 2;
                }
                else if (IsLiteralStart(source, index))
                {
                    end = SkipLiteral(source, index);
                }
                else
                {
                    index++;
                    continue;
                }
                for (var position = index; position < end; position++)
                {
                    if (code[position] != '\n' && code[position] != '\r')
                    {
                        code[position] = ' ';
                    }
                }
                index = end;
            }
            return code.ToString();
        }

        /// <summary>
        /// Whether a string or character literal starts at <paramref name="index"/>: a quote, or a quote after one or two of
        /// the '@' and '$' prefixes.
        /// </summary>
        static bool IsLiteralStart(string source, int index)
        {
            var position = index;
            while (position < source.Length && position - index < 2 && (source[position] == '@' || source[position] == '$'))
            {
                position++;
            }
            if (position >= source.Length)
            {
                return false;
            }
            return source[position] == '"' || (position == index && source[position] == '\'');
        }

        /// <summary>
        /// Returns the position just after the literal that starts at <paramref name="index"/>, skipping the holes of an
        /// interpolated string, with any literals inside them.
        /// </summary>
        static int SkipLiteral(string source, int index)
        {
            if (source[index] == '\'')
            {
                var position = index + 1;
                while (position < source.Length && source[position] != '\'')
                {
                    position += source[position] == '\\' ? 2 : 1;
                }
                return Math.Min(position + 1, source.Length);
            }

            var verbatim = false;
            var interpolated = false;
            while (source[index] != '"')
            {
                verbatim |= source[index] == '@';
                interpolated |= source[index] == '$';
                index++;
            }

            var quoteCount = 0;
            while (index + quoteCount < source.Length && source[index + quoteCount] == '"')
            {
                quoteCount++;
            }
            if (quoteCount >= 3)
            {
                // A raw string literal ends at the next run of as many quotes as it opened with.
                var rawEnd = source.IndexOf(new string('"', quoteCount), index + quoteCount, StringComparison.Ordinal);
                return rawEnd < 0 ? source.Length : rawEnd + quoteCount;
            }

            index++;
            while (index < source.Length)
            {
                var character = source[index];
                var next = index + 1 < source.Length ? source[index + 1] : '\0';
                if (verbatim && character == '"' && next == '"')
                {
                    index += 2;
                }
                else if (!verbatim && character == '\\')
                {
                    index += 2;
                }
                else if (character == '"')
                {
                    return index + 1;
                }
                else if (interpolated && character == '{' && next == '{')
                {
                    index += 2;
                }
                else if (interpolated && character == '{')
                {
                    index = SkipInterpolationHole(source, index);
                }
                else
                {
                    index++;
                }
            }
            return source.Length;
        }

        /// <summary>
        /// Returns the position just after the interpolation hole whose opening brace is at <paramref name="index"/>.
        /// </summary>
        static int SkipInterpolationHole(string source, int index)
        {
            var depth = 0;
            while (index < source.Length)
            {
                var character = source[index];
                if (IsLiteralStart(source, index))
                {
                    index = SkipLiteral(source, index);
                    continue;
                }
                if (character == '{')
                {
                    depth++;
                }
                else if (character == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return index + 1;
                    }
                }
                index++;
            }
            return source.Length;
        }
    }
}
