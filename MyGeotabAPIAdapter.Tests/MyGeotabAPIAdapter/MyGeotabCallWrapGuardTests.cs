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
    /// Guards the MyGeotab API Adapter's pausing services against a call to MyGeotab made outside their awaiter. A service in
    /// the middle of such a call (the MyGeotab API helper's retries can go on for a long time) counts as paused for database
    /// maintenance only if the call runs through <c>awaiter.WaitForMyGeotabCallAsync</c>; otherwise maintenance waits for the
    /// service until its time limit. So in every service file (MyGeotabAPIAdapter/Services/*.cs) other than the named
    /// exclusions, each call that reaches MyGeotab must sit inside the argument list of an
    /// <c>awaiter.WaitForMyGeotabCallAsync(</c> call: a feed's <c>GetFeedDataBatchAsync</c>, a cache's
    /// <c>InitializeAsync</c> and <c>UpdateGeotabObjectCacheAsync</c>, the device and diagnostic filters (which can wait on a
    /// shared cache's call to MyGeotab), every <c>...Async</c> call on <c>myGeotabAPIHelper</c> or its
    /// <c>MyGeotabAPI</c>, and the DVIRLog Manipulator's two helpers that call MyGeotab. A new service file is checked
    /// unless it is added to the exclusions. The files outside the services folder that call MyGeotab on a pausing
    /// service's behalf, through that service's awaiter, are checked the same way, against their own name for the awaiter;
    /// every file there that holds a service's awaiter in a field must be listed among them.
    /// The other way round, the services that don't pause, and the database maintenance service, must make no MyGeotab
    /// call wait at all, since its hold would be wrong there.
    /// </summary>
    /// <remarks>
    /// Limits: this is a textual scan of the source, with comments and literals blanked, not a semantic one.
    /// <list type="bullet">
    /// <item>It recognises the calls by name: the feeds and caches by a receiver whose name ends in <c>Feeder</c> or
    /// <c>Cacher</c>, and the helper by the field name <c>myGeotabAPIHelper</c>. A call through a differently named variable,
    /// or through a service's own helper method other than the two named, is not seen; the pinned count of wrapped calls
    /// catches a call the scan stops recognising, not a new one it never recognised.</item>
    /// <item>It checks that a call is written inside the wrap's argument list, not that the wrap is awaited, nor that it is
    /// given the service's stop token (see <see cref="ApiPolicyCancellationGuardTests"/> for where the stop token may go).</item>
    /// <item>Interpolated strings are blanked whole, holes included: a call written inside a hole is not seen.</item>
    /// </list>
    /// </remarks>
    public class MyGeotabCallWrapGuardTests
    {
        const string NotPausing = "it does not take part in the pause for database maintenance, so holding it after a call would be wrong";
        const string RunsMaintenance = "it runs database maintenance and asks the other services to pause; it never pauses itself, and a hold after a call would wait for its own maintenance to end";
        const string NoMyGeotabCall = "it makes no call to MyGeotab";

        /// <summary>
        /// The service files not checked, with the reason. A file excluded because it makes no call to MyGeotab must hold
        /// none of the calls this guard checks, and a file excluded because a hold after a call would be wrong in it must hold
        /// no MyGeotab call wait, so that the exclusion can't outlive its reason. The files excluded as not pausing must be
        /// the services that Program.cs sets not to pause for database maintenance, so that the two lists can't drift apart.
        /// Program.cs stands in here for the setting that decides at run time: each service's own
        /// <c>stateMachine.RegisterService(nameof(...), ...)</c> call in its StartAsync, which overrides Program.cs. A change that
        /// makes a service pause, or stop pausing, must change both, and this list with them; the guard doesn't read that call.
        /// </summary>
        static readonly (string File, string Reason)[] ExcludedServices =
        [
            ("Orchestrator2.cs", NotPausing),
            ("ControllerProcessor2.cs", NotPausing),
            ("UnitOfMeasureProcessor2.cs", NotPausing),
            ("DatabaseMaintenanceService2.cs", RunsMaintenance),
            ("FaultDataLocationService2.cs", NoMyGeotabCall),
            ("StatusDataLocationService2.cs", NoMyGeotabCall),
            ("GcapWriterHeartbeatService.cs", NoMyGeotabCall),
        ];

        /// <summary>
        /// The calls left unwrapped on purpose, by file and called method, with the reason. Each must match exactly one call,
        /// so that an exemption can't outlive the call it was made for.
        /// </summary>
        static readonly (string File, string Call, string Reason)[] UnwrappedCalls =
        [
            ("ExceptionEventProcessor2.cs", "ApplyZoneStopFilterAsync", "deliberately not wrapped: the zone-stop filter's wait for the Rule cache and its look-ups of Rules count as paused inside the filter itself (checked here too, in GeotabZoneStopFilterer.cs), and a wrap around it would nest with them and log misleadingly"),
        ];

        /// <summary>
        /// The files outside the services folder that are checked as a service file is, by path from the repository root,
        /// each with the name under which it holds the awaiter of the service on whose behalf it calls MyGeotab, and the
        /// reason. Each must exist and hold at least one call this guard checks, so that the entry can't outlive its reason,
        /// and every file outside the services folder that holds a service's awaiter in a field must be listed.
        /// </summary>
        static readonly (string Path, string Awaiter, string Reason)[] CheckedFilesOutsideServices =
        [
            (Path.Combine("MyGeotabAPIAdapter", "GeotabZoneStopFilterer.cs"), "exceptionEventProcessorAwaiter", "the zone-stop filter runs on ExceptionEventProcessor2's behalf and looks up Rules via the MyGeotab API through that service's awaiter"),
        ];

        // How each service file names its awaiter.
        const string ServiceAwaiter = "awaiter";

        /// <summary>
        /// The helper methods whose own calls to MyGeotab are not wrapped inside them, by file and method, with the reason.
        /// Each must hold exactly one such call.
        /// </summary>
        static readonly (string File, string Method, string Reason)[] HelperMethods =
        [
            ("DVIRLogManipulator2.cs", "GetDVIRLogAndDVIRDefectAsync", "a helper that calls MyGeotab: every call of it is checked instead"),
            ("DVIRLogManipulator2.cs", "UpdateDVIRLogInMyGeotabDatabaseAsync", "a helper that calls MyGeotab: every call of it is checked instead"),
        ];

        // How many wrapped calls the checked services make: 14 feeds, 13 device filters and 2 diagnostic filters in the feed
        // services, and the DVIRLog feed's defect look-up; 8 caches' InitializeAsync and UpdateGeotabObjectCacheAsync; the
        // DutyStatusAvailability MultiCall; the DVIRLog Manipulator's read and write; and, outside the services folder, the
        // zone-stop filter's Rule look-up. Pinned, so that a call the scan stops recognising fails the test instead of going
        // unchecked: when you add or remove one, check that it is wrapped and update this.
        const int ExpectedWrappedCallCount = 50;

        /// <summary>
        /// The calls that reach MyGeotab, each with how a failure message names it. A match ends at the call's opening
        /// parenthesis, or at the opening angle bracket of its type arguments.
        /// </summary>
        static readonly (string Kind, Regex Pattern)[] GuardedCalls =
        [
            ("a feed's GetFeedDataBatchAsync", new(@"\b\w+Feeder\s*\.\s*GetFeedDataBatchAsync\s*\(", RegexOptions.Compiled)),
            ("a cache's InitializeAsync or UpdateGeotabObjectCacheAsync", new(@"\b\w+Cacher\s*\.\s*(?:InitializeAsync|UpdateGeotabObjectCacheAsync)\s*\(", RegexOptions.Compiled)),
            ("a device, diagnostic or zone-stop filter", new(@"\b\w+\s*\.\s*(?:ApplyDeviceFilterAsync|ApplyDiagnosticFilterAsync|ApplyZoneStopFilterAsync)\s*\(", RegexOptions.Compiled)),
            ("a call on the MyGeotab API helper", new(@"\bmyGeotabAPIHelper\s*\.\s*(?:MyGeotabAPI\s*\.\s*)?\w+Async\s*[<(]", RegexOptions.Compiled)),
            ("a DVIRLog helper that calls MyGeotab", new(@"\b(?:GetDVIRLogAndDVIRDefectAsync|UpdateDVIRLogInMyGeotabDatabaseAsync)\s*\(", RegexOptions.Compiled)),
        ];

        /// <summary>
        /// The wrap: the MyGeotab call wait of the awaiter named <paramref name="awaiter"/>, with any type arguments, up to its
        /// opening parenthesis.
        /// </summary>
        static Regex Wrap(string awaiter) => new($@"\b{Regex.Escape(awaiter)}\s*\.\s*WaitForMyGeotabCallAsync\s*(?:<[^;{{}}]*?>\s*)?\(");

        // Any call of a MyGeotab call wait, whatever it is called on: none may appear in a service where a hold would be wrong.
        static readonly Regex AnyMyGeotabCallWait = new(@"\bWaitForMyGeotabCallAsync\s*(?:<[^;{}]*?>\s*)?\(", RegexOptions.Compiled);

        // In Program.cs, the condition under which a service is set not to pause for database maintenance.
        static readonly Regex NotPausingCondition = new(@"\bif\s*\((?<condition>[^{};]*)\)\s*\{\s*options\s*\.\s*PauseForDatabaseMaintenance\s*=\s*false\s*;", RegexOptions.Compiled);

        // One test of that condition: the service is one named service.
        static readonly Regex NotPausingTest = new(@"\bserviceName\s*==\s*nameof\s*\(\s*(?<service>\w+)\s*\)", RegexOptions.Compiled);

        enum CallStatus
        {
            Wrapped,
            Unwrapped,
            UnwrappedOnPurpose,
            InAHelperMethod,
        }

        sealed record CallSite(string File, int Line, string Kind, string Call, CallStatus Status)
        {
            public override string ToString() => $"{File}:{Line}: {Kind} ({Call})";
        }

        [Fact]
        public void EveryMyGeotabCallInAPausingService_RunsThroughItsAwaiter_ExceptTheNamedExemptions()
        {
            var servicesDirectory = Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter", "Services");
            var files = Directory.EnumerateFiles(servicesDirectory, "*.cs")
                .Select(file => (File: Path.GetFileName(file), Source: File.ReadAllText(file)))
                .ToList();

            var missingExclusions = ExcludedServices.Where(exclusion => !files.Any(file => file.File == exclusion.File)).Select(exclusion => exclusion.File).ToList();
            Assert.True(missingExclusions.Count == 0, $"Excluded service files that no longer exist: {string.Join(", ", missingExclusions)}. Remove them from {nameof(ExcludedServices)}.");

            var callsInServicesWithoutMyGeotabCalls = files
                .Where(file => ExcludedServices.Any(exclusion => exclusion.File == file.File && exclusion.Reason == NoMyGeotabCall))
                .SelectMany(file => FindCalls(file.File, file.Source))
                .ToList();
            Assert.True(callsInServicesWithoutMyGeotabCalls.Count == 0, $"A service excluded because it makes no call to MyGeotab now makes one; check it and, if it pauses, take it out of {nameof(ExcludedServices)}:" + Environment.NewLine + string.Join(Environment.NewLine, callsInServicesWithoutMyGeotabCalls));

            var waitsInServicesThatMustNotHold = files
                .Where(file => ExcludedServices.Any(exclusion => exclusion.File == file.File && (exclusion.Reason == NotPausing || exclusion.Reason == RunsMaintenance)))
                .SelectMany(file =>
                {
                    var code = BlankCommentsAndLiterals(file.Source);
                    return AnyMyGeotabCallWait.Matches(code).Select(match => $"{file.File}:{code.Take(match.Index).Count(character => character == '\n') + 1}");
                })
                .ToList();
            Assert.True(waitsInServicesThatMustNotHold.Count == 0, "A MyGeotab call wait counts the service as paused and holds it until database maintenance ends: wrong in a service that does not pause, and in the one that runs maintenance, which would wait for its own maintenance to end. Call MyGeotab there without it:" + Environment.NewLine + string.Join(Environment.NewLine, waitsInServicesThatMustNotHold));

            var notPausingInProgram = ServicesSetNotToPause();
            var notPausingHere = ExcludedServices.Where(exclusion => exclusion.Reason == NotPausing).Select(exclusion => Path.GetFileNameWithoutExtension(exclusion.File)).ToList();
            Assert.True(notPausingInProgram.Order(StringComparer.Ordinal).SequenceEqual(notPausingHere.Order(StringComparer.Ordinal)), $"Program.cs sets these services not to pause for database maintenance: {string.Join(", ", notPausingInProgram)}; {nameof(ExcludedServices)} excludes these as not pausing: {string.Join(", ", notPausingHere)}. Make the two lists match.");

            var calls = files
                .Where(file => !ExcludedServices.Any(exclusion => exclusion.File == file.File))
                .SelectMany(file => FindCalls(file.File, file.Source))
                .ToList();

            var holdersOutsideServices = FilesOutsideServicesHoldingAnAwaiter();
            var listedOutsideServices = CheckedFilesOutsideServices.Select(checkedFile => checkedFile.Path).ToList();
            Assert.True(holdersOutsideServices.Order(StringComparer.Ordinal).SequenceEqual(listedOutsideServices.Order(StringComparer.Ordinal)), $"These files outside the services folder hold a service's awaiter in a field: {string.Join(", ", holdersOutsideServices)}; {nameof(CheckedFilesOutsideServices)} lists: {string.Join(", ", listedOutsideServices)}. A file that holds a pausing service's awaiter may call MyGeotab on that service's behalf: list it, with its name for the awaiter, so that its calls are checked.");

            foreach (var checkedFile in CheckedFilesOutsideServices)
            {
                var fullPath = Path.Combine(FindRepositoryRoot(), checkedFile.Path);
                Assert.True(File.Exists(fullPath), $"The checked file {checkedFile.Path} ({checkedFile.Reason}) no longer exists. Remove it from {nameof(CheckedFilesOutsideServices)}, or name where its calls to MyGeotab went.");
                var callsInFile = FindCalls(Path.GetFileName(fullPath), File.ReadAllText(fullPath), HelperMethods, checkedFile.Awaiter);
                Assert.True(callsInFile.Count != 0, $"The checked file {checkedFile.Path} ({checkedFile.Reason}) holds no call this guard checks. If it no longer calls MyGeotab, remove it from {nameof(CheckedFilesOutsideServices)}.");
                calls.AddRange(callsInFile);
            }

            // The problems first, so that an unwrapped call is named rather than only counted.
            var unwrapped = calls.Where(call => call.Status == CallStatus.Unwrapped).ToList();
            Assert.True(unwrapped.Count == 0, "Each of these calls to MyGeotab must run through the service's awaiter (await awaiter.WaitForMyGeotabCallAsync(() => <call>, stopToken)), so that the service counts as paused for database maintenance while the call goes on, or be named with its reason in this test:" + Environment.NewLine + string.Join(Environment.NewLine, unwrapped));

            foreach (var exemption in UnwrappedCalls)
            {
                var matches = calls.Where(call => call.Status == CallStatus.UnwrappedOnPurpose && call.File == exemption.File && call.Call.EndsWith(exemption.Call, StringComparison.Ordinal)).ToList();
                Assert.True(matches.Count == 1, $"The exemption for {exemption.Call} in {exemption.File} ({exemption.Reason}) matches {matches.Count} calls, not one.");
            }
            foreach (var helper in HelperMethods)
            {
                var matches = calls.Where(call => call.Status == CallStatus.InAHelperMethod && call.File == helper.File && call.Call.StartsWith(helper.Method + ":", StringComparison.Ordinal)).ToList();
                Assert.True(matches.Count == 1, $"The helper method {helper.Method} in {helper.File} ({helper.Reason}) holds {matches.Count} calls to MyGeotab, not one.");
            }

            var wrapped = calls.Count(call => call.Status == CallStatus.Wrapped);
            Assert.True(wrapped == ExpectedWrappedCallCount, $"The scan found {wrapped} wrapped calls to MyGeotab, not {ExpectedWrappedCallCount}. If one was added or removed, check that it is wrapped and update {nameof(ExpectedWrappedCallCount)}:" + Environment.NewLine + string.Join(Environment.NewLine, calls.Where(call => call.Status == CallStatus.Wrapped)));
        }

        /// <summary>
        /// The scan itself, on a sample: it accepts wrapped calls, one written over two lines and one inside a lambda's body,
        /// ignores decoys in a comment and a string and a helper property that is not a call, and exempts the named unwrapped
        /// call and the calls inside a named helper method, but not the helper's own call site. It rejects a call taken out of
        /// its wrap, a call after the wrap's closing parenthesis, and a call inside another awaiter wait.
        /// </summary>
        [Fact]
        public void TheScan_AcceptsWrappedCalls_AndRejectsACallOutsideTheWrap()
        {
            const string source = """
                class ExceptionEventProcessor2
                {
                    async Task IterateAsync(CancellationToken stopToken)
                    {
                        // await sampleGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource);
                        logger.Info("myGeotabAPIHelper.GetAsync<Device>(search) (");
                        await awaiter.WaitForMyGeotabCallAsync(() => sampleGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource), stopToken);
                        var filtered = await awaiter.WaitForMyGeotabCallAsync(
                            () => geotabDeviceFilterer.ApplyDeviceFilterAsync(cancellationTokenSource, entities), stopToken);
                        await awaiter.WaitForMyGeotabCallAsync(async () =>
                        {
                            results = await myGeotabAPIHelper.MyGeotabAPI.MultiCallAsync(calls.ToArray());
                            done = true;
                        }, stopToken);
                        await awaiter.WaitForMyGeotabCallAsync(() => GetDVIRLogAndDVIRDefectAsync(record), stopToken);
                        var limit = myGeotabAPIHelper.GetFeedResultLimitDefault;
                        filtered = await geotabZoneStopFilterer.ApplyZoneStopFilterAsync(filtered, stopToken);
                    }

                    async Task<(DVIRLog dvirLog, DVIRDefect dvirDefect)> GetDVIRLogAndDVIRDefectAsync(DbUpdDVIRDefectUpdate2 record)
                    {
                        var logs = await myGeotabAPIHelper.GetAsync<DVIRLog>(new DVIRLogSearch(), 30);
                        return (logs[0], null);
                    }
                }
                """;
            var helperMethods = new[] { ("ExceptionEventProcessor2.cs", "GetDVIRLogAndDVIRDefectAsync", "sample") };

            var calls = FindCalls("ExceptionEventProcessor2.cs", source, helperMethods);
            Assert.Equal(6, calls.Count);
            Assert.Equal(4, calls.Count(call => call.Status == CallStatus.Wrapped));
            Assert.Equal("geotabZoneStopFilterer.ApplyZoneStopFilterAsync", Assert.Single(calls, call => call.Status == CallStatus.UnwrappedOnPurpose).Call);
            Assert.Equal("GetDVIRLogAndDVIRDefectAsync:myGeotabAPIHelper.GetAsync", Assert.Single(calls, call => call.Status == CallStatus.InAHelperMethod).Call);

            var takenOutOfItsWrap = source.Replace(
                "await awaiter.WaitForMyGeotabCallAsync(() => sampleGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource), stopToken);",
                "await sampleGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource);");
            var afterTheWrap = source.Replace(
                "var limit = myGeotabAPIHelper.GetFeedResultLimitDefault;",
                "await awaiter.WaitForMyGeotabCallAsync(() => Task.CompletedTask, stopToken); await sampleGeotabObjectCacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);");
            var inAnotherWait = source.Replace(
                "await awaiter.WaitForMyGeotabCallAsync(() => GetDVIRLogAndDVIRDefectAsync(record), stopToken);",
                "await awaiter.WaitForDelayAsync(GetDVIRLogAndDVIRDefectAsync(record), \"for MyGeotab\", stopToken);");
            var mutants = new[] { takenOutOfItsWrap, afterTheWrap, inAnotherWait };
            Assert.All(mutants, mutant => Assert.NotEqual(source, mutant));
            Assert.Equal("sampleGeotabObjectFeeder.GetFeedDataBatchAsync", Assert.Single(FindCalls("ExceptionEventProcessor2.cs", takenOutOfItsWrap, helperMethods), call => call.Status == CallStatus.Unwrapped).Call);
            Assert.Equal("sampleGeotabObjectCacher.UpdateGeotabObjectCacheAsync", Assert.Single(FindCalls("ExceptionEventProcessor2.cs", afterTheWrap, helperMethods), call => call.Status == CallStatus.Unwrapped).Call);
            Assert.Equal("GetDVIRLogAndDVIRDefectAsync", Assert.Single(FindCalls("ExceptionEventProcessor2.cs", inAnotherWait, helperMethods), call => call.Status == CallStatus.Unwrapped).Call);
        }

        /// <summary>
        /// The scan of a file outside the services folder, on a sample: a call there is wrapped only by the MyGeotab call wait
        /// of the awaiter under the name the file is checked with, not by another awaiter's, and not when taken out of the wrap.
        /// </summary>
        [Fact]
        public void TheScan_OfAFileOutsideTheServices_AcceptsOnlyTheWrapOfItsNamedAwaiter()
        {
            const string file = "GeotabZoneStopFilterer.cs";
            const string awaiter = "exceptionEventProcessorAwaiter";
            const string call = "myGeotabAPIHelper.GetAsync<Rule>(new RuleSearch { Id = ruleId }, 30)";
            const string wrappedCall = "exceptionEventProcessorAwaiter.WaitForMyGeotabCallAsync(() => " + call + ", cancellationToken, holdAfterFailure: true)";
            const string source = """
                class GeotabZoneStopFilterer
                {
                    public async Task<List<ExceptionEvent>> ApplyZoneStopFilterAsync(List<ExceptionEvent> exceptionEventsToBeFiltered, CancellationToken cancellationToken)
                    {
                        var rules = await exceptionEventProcessorAwaiter.WaitForMyGeotabCallAsync(() => myGeotabAPIHelper.GetAsync<Rule>(new RuleSearch { Id = ruleId }, 30), cancellationToken, holdAfterFailure: true);
                        return exceptionEventsToBeFiltered;
                    }
                }
                """;
            var noHelperMethods = Array.Empty<(string File, string Method, string Reason)>();

            // The method's declaration is not a call: the look-up is the only one.
            Assert.Equal("myGeotabAPIHelper.GetAsync", Assert.Single(FindCalls(file, source, noHelperMethods, awaiter), call => call.Status == CallStatus.Wrapped).Call);
            Assert.Single(FindCalls(file, source, noHelperMethods, awaiter));

            // Checked against the services' name for the awaiter, the same call is not wrapped.
            Assert.Equal(CallStatus.Unwrapped, Assert.Single(FindCalls(file, source, noHelperMethods)).Status);

            var throughAnotherAwaiter = source.Replace("exceptionEventProcessorAwaiter.", "ruleProcessorAwaiter.");
            var takenOutOfItsWrap = source.Replace(wrappedCall, call);
            Assert.All(new[] { throughAnotherAwaiter, takenOutOfItsWrap }, mutant => Assert.NotEqual(source, mutant));
            Assert.Equal(CallStatus.Unwrapped, Assert.Single(FindCalls(file, throughAnotherAwaiter, noHelperMethods, awaiter)).Status);
            Assert.Equal(CallStatus.Unwrapped, Assert.Single(FindCalls(file, takenOutOfItsWrap, noHelperMethods, awaiter)).Status);
        }

        static List<CallSite> FindCalls(string file, string source) => FindCalls(file, source, HelperMethods);

        /// <summary>
        /// The calls to MyGeotab in the service file <paramref name="file"/>, each with its line and whether it is wrapped,
        /// unwrapped on purpose, inside one of <paramref name="helperMethods"/> (its call then named
        /// <c>&lt;method&gt;:&lt;call&gt;</c>), or unwrapped. A call is wrapped only by the MyGeotab call wait of the awaiter
        /// that the file names <paramref name="awaiter"/>. A helper method's declaration is not a call.
        /// </summary>
        static List<CallSite> FindCalls(string file, string source, IEnumerable<(string File, string Method, string Reason)> helperMethods, string awaiter = ServiceAwaiter)
        {
            var code = BlankCommentsAndLiterals(source);
            var wraps = Wrap(awaiter).Matches(code).Select(match => (Open: match.Index + match.Length - 1, Close: MatchingClose(code, match.Index + match.Length - 1))).ToList();
            var helperBodies = helperMethods
                .Where(helper => helper.File == file)
                .Select(helper => (helper.Method, Body: MethodBody(code, helper.Method)))
                .Where(helper => helper.Body != null)
                .ToList();

            var calls = new List<CallSite>();
            foreach (var (kind, pattern) in GuardedCalls)
            {
                foreach (Match match in pattern.Matches(code))
                {
                    var open = match.Index + match.Length - 1;
                    if (code[open] == '(' && IsDeclaration(code, open))
                    {
                        continue;
                    }
                    var call = Normalize(match.Value[..^1]);
                    var line = code.Take(match.Index).Count(character => character == '\n') + 1;
                    var helper = helperBodies.FirstOrDefault(helper => helper.Body.Value.Open < match.Index && match.Index < helper.Body.Value.Close);
                    CallStatus status;
                    if (UnwrappedCalls.Any(exemption => exemption.File == file && call.EndsWith(exemption.Call, StringComparison.Ordinal)))
                    {
                        status = CallStatus.UnwrappedOnPurpose;
                    }
                    else if (helper.Method != null)
                    {
                        status = CallStatus.InAHelperMethod;
                        call = $"{helper.Method}:{call}";
                    }
                    else if (wraps.Any(wrap => wrap.Open < match.Index && match.Index < wrap.Close))
                    {
                        status = CallStatus.Wrapped;
                    }
                    else
                    {
                        status = CallStatus.Unwrapped;
                    }
                    calls.Add(new CallSite(file, line, kind, call, status));
                }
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
        /// The positions of the braces of the body of the method named <paramref name="method"/> declared in
        /// <paramref name="code"/>, or null if it declares none with a block body.
        /// </summary>
        static (int Open, int Close)? MethodBody(string code, string method)
        {
            foreach (Match match in Regex.Matches(code, $@"\b{Regex.Escape(method)}\s*\("))
            {
                var open = match.Index + match.Length - 1;
                var after = MatchingClose(code, open) + 1;
                while (after < code.Length && char.IsWhiteSpace(code[after]))
                {
                    after++;
                }
                if (after < code.Length && code[after] == '{')
                {
                    return (after, MatchingClose(code, after));
                }
            }
            return null;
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

        // A field that holds a service's awaiter.
        static readonly Regex AwaiterField = new(@"\breadonly\s+IBackgroundServiceAwaiter\s*<", RegexOptions.Compiled);

        /// <summary>
        /// The source files of the adapter outside its services folder (and its build output) that declare a field holding a
        /// service's awaiter, by path from the repository root: the files that can call MyGeotab on a service's behalf
        /// through its awaiter.
        /// </summary>
        static List<string> FilesOutsideServicesHoldingAnAwaiter()
        {
            var root = FindRepositoryRoot();
            var adapterDirectory = Path.Combine(root, "MyGeotabAPIAdapter");
            var skippedDirectories = new[] { "Services", "bin", "obj" }.Select(directory => Path.Combine(adapterDirectory, directory) + Path.DirectorySeparatorChar).ToList();
            return Directory.EnumerateFiles(adapterDirectory, "*.cs", SearchOption.AllDirectories)
                .Where(file => !skippedDirectories.Any(directory => file.StartsWith(directory, StringComparison.OrdinalIgnoreCase)))
                .Where(file => AwaiterField.IsMatch(BlankCommentsAndLiterals(File.ReadAllText(file))))
                .Select(file => Path.GetRelativePath(root, file))
                .ToList();
        }

        static string FindRepositoryRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.sln")) && Directory.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter")))
                {
                    return directory.FullName;
                }
            }
            throw new InvalidOperationException($"No folder above '{AppContext.BaseDirectory}' holds MyGeotabAPIAdapter.sln and the MyGeotabAPIAdapter project.");
        }

        /// <summary>
        /// The services that Program.cs sets not to pause for database maintenance: those named in the condition of the one
        /// statement that sets a service's <c>PauseForDatabaseMaintenance</c> to false. The condition must be a list of
        /// <c>serviceName == nameof(...)</c> tests joined by <c>||</c>, so that a change to its form fails the test rather than
        /// being misread.
        /// </summary>
        static List<string> ServicesSetNotToPause()
        {
            var code = BlankCommentsAndLiterals(File.ReadAllText(Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter", "Program.cs")));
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
        /// every position and line break. Interpolated strings are blanked whole, holes included: no call this guard
        /// checks is written inside one.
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
