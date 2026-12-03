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
    /// Guards the MyGeotab API Adapter's source against a retry policy that a stop can't end, and against the stop token
    /// reaching a database command. The database policies retry for as long as the database stays unreachable, so a policy
    /// call on a service's iteration path must be given the service's stop token (its stopping token linked with the
    /// adapter's stop signal), or the stop waits out the host's shutdown timeout and the process ends with an error. The stop
    /// token must go nowhere else but to waits and stop checks: a command cancelled on SQL Server raises an error that the
    /// services treat as fatal. And a stop's cancellation must pass the catches in the policies' actions, which would
    /// otherwise log it as an error, and the services' catches that turn a cancellation into a failure.
    /// </summary>
    public class ApiPolicyCancellationGuardTests
    {
        const string StartUp = "start-up: a stop during start-up behaves as before";

        /// <summary>
        /// The methods whose policy calls are not given the stop token, by file name and method name, with the reason. Each
        /// must hold exactly one policy call, so that an exemption can't outlive the call it was made for.
        /// </summary>
        static readonly (string File, string Method, string Reason)[] Exemptions =
        [
            ("AuditLogProcessor2.cs", "StartAsync", StartUp),
            ("BinaryDataProcessor2.cs", "StartAsync", StartUp),
            ("ChargeEventProcessor2.cs", "StartAsync", StartUp),
            ("ControllerProcessor2.cs", "StartAsync", StartUp),
            ("DatabaseMaintenanceService2.cs", "StartAsync", StartUp),
            ("DatabaseMaintenanceService2.cs", "GetCurrentDBPartitionInfoAsync", "start-up: called only from StartAsync"),
            ("DeviceProcessor2.cs", "StartAsync", StartUp),
            ("DeviceStatusInfoProcessor2.cs", "StartAsync", StartUp),
            ("DiagnosticProcessor2.cs", "StartAsync", StartUp),
            ("DriverChangeProcessor2.cs", "StartAsync", StartUp),
            ("DutyStatusAvailabilityProcessor2.cs", "StartAsync", StartUp),
            ("DutyStatusLogProcessor2.cs", "StartAsync", StartUp),
            ("DVIRLogManipulator2.cs", "StartAsync", StartUp),
            ("DVIRLogProcessor2.cs", "StartAsync", StartUp),
            ("ExceptionEventProcessor2.cs", "StartAsync", StartUp),
            ("FailureModeProcessor2.cs", "StartAsync", StartUp),
            ("FaultDataLocationService2.cs", "StartAsync", StartUp),
            ("FaultDataProcessor2.cs", "StartAsync", StartUp),
            ("FuelAndEnergyUsedProcessor2.cs", "StartAsync", StartUp),
            ("GroupProcessor2.cs", "StartAsync", StartUp),
            ("LogRecordProcessor2.cs", "StartAsync", StartUp),
            ("RuleProcessor2.cs", "StartAsync", StartUp),
            ("ShipmentLogProcessor2.cs", "StartAsync", StartUp),
            ("StatusDataLocationService2.cs", "StartAsync", StartUp),
            ("StatusDataProcessor2.cs", "StartAsync", StartUp),
            ("TripProcessor2.cs", "StartAsync", StartUp),
            ("UnitOfMeasureProcessor2.cs", "StartAsync", StartUp),
            ("UserProcessor2.cs", "StartAsync", StartUp),
            ("ZoneProcessor2.cs", "StartAsync", StartUp),
            ("ZoneTypeProcessor2.cs", "StartAsync", StartUp),
            ("ServiceTracker.cs", "InitializeDbOServiceTrackingListAsync", "runs from the constructor, before the host starts"),
            ("GcapWriterStatusReporter.cs", "RecordServiceStartAsync", "start-up: called only from the services' StartAsync"),
        ];

        /// <summary>
        /// The one policy call given the grace token instead of the stop token: the delete that records a DVIR update MyGeotab
        /// already accepted, which a stop must not leave queued to be applied again.
        /// </summary>
        static readonly (string File, string Method, string Token) GraceCall = ("DVIRLogManipulator2.cs", "DeleteProcessedDbUpdDVIRDefectUpdate2Async", "adapterStopTokens.Grace");

        // How many policy calls the API Adapter makes, and how many of their actions catch every exception. Pinned, so that a
        // call or a catch the scan stops recognising fails the test instead of going unchecked: when you add or remove one,
        // check that it follows the rules above and update these. The policy calls include the second write of each of the
        // five insert-only feed processors (FaultData, StatusData, LogRecord, AuditLog, BinaryData) that recovers a batch
        // whose write failed on a duplicate key; it passes the same local delegate as the first write, whose catches are
        // counted once. The partition run has two: one around each call of the PostgreSQL partition function, which it calls
        // until it reports that no partitions remain, and one around the SQL Server procedure.
        const int ExpectedPolicyCallCount = 110;
        const int ExpectedIterationPathCatchAllCount = 68;

        // The two database object caches' policy calls, which the services read through.
        const int ExpectedCachePolicyCallCount = 2;

        // How many services turn an unexpected cancellation into an error (CancellationWrap). Pinned for the same reason.
        const int ExpectedServiceCancellationWrapCount = 28;

        // The one form of the stop token's source: the service's stopping token linked with the adapter's stop signal, so that
        // a stop ends the service's waits and retries whichever service the host stops first. And how many services declare
        // it, pinned for the same reason as the counts above.
        const string StopTokenSourceDeclaration = "using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);";
        const int ExpectedStopTokenSourceDeclarationCount = 30;

        // An assignment to the stop token's source, its declaration included (but not a comparison).
        static readonly Regex StopTokenSourceAssignment = new(@"\bstopTokenSource\s*=(?!=)", RegexOptions.Compiled);

        // A call of ExecuteAsync on a variable, field or property whose name says it is a policy, including through ! or ?.
        static readonly Regex PolicyExecuteCall = new(@"\b(\w*[Pp]olicy\w*)\s*!?\s*\??\s*\.\s*ExecuteAsync\s*\(", RegexOptions.Compiled);

        // A method declaration: modifiers, a return type (a tuple's parentheses included), a name, any type parameters, then its
        // parameter list. Unlike the DIG Adapter guard's, it also sees a generic method's name.
        static readonly Regex MethodDeclaration = new(@"^[ \t]*(?:(?:public|private|protected|internal|static|async|override|virtual|sealed)\s+)+(?:[\w<>\[\],.?\s]|\([\w<>\[\],.?\s]*\))+?\s+(\w+)\s*(?:<[\w\s,]+>)?\s*\(", RegexOptions.Compiled | RegexOptions.Multiline);

        // Tokens that cancel nothing.
        static readonly Regex NoTokenArgument = new(@"^(default|default\s*\(\s*CancellationToken\s*\)|CancellationToken\.None|new\s+CancellationToken\s*\(.*\))$", RegexOptions.Compiled | RegexOptions.Singleline);

        // A catch of every exception: with a variable, without one, or bare. Only one with a variable can carry the filter that
        // lets a stop's cancellation through it.
        static readonly Regex CatchAll = new(@"\bcatch\s*(?:\(\s*(?:System\s*\.\s*)?Exception(?:\s+(\w+))?\s*\)|(?=\{))", RegexOptions.Compiled);

        // The stop token and its source.
        static readonly Regex StopTokenUse = new(@"\bstopToken(Source)?\b", RegexOptions.Compiled);

        // The calls that may be given the stop token, besides a policy's ExecuteAsync and the methods declared with a
        // stopToken parameter: waits, and the predicates that tell a stop from a failure.
        static readonly Regex WaitOrStopCheckCallee = new(@"^(Task\.Delay|\w+\.WaitAsync|awaiter\.Wait\w*|AdapterStopTokens\.IsStop|AdapterStopTokens\.IsStopOrGraceEnd|AdapterStopTokens\.IsStopping)$", RegexOptions.Compiled);

        // The MyGeotab API helper's calls, which may be given the stop token too: it ends their retries and the waits between
        // them, and a read's request, and reaches no database command.
        static readonly Regex MyGeotabCallCallee = new(@"^myGeotabAPIHelper\.(GetAsync|GetFeedAsync|AddAsync|SetAsync|GetVersionInformationAsync|AuthenticateMyGeotabApiAsync)$", RegexOptions.Compiled);

        // The adapter's stop signal and grace token, read from the services' IAdapterStopTokens.
        static readonly Regex AdapterStopSignalUse = new(@"\badapterStopTokens\s*!?\s*\??\s*\.\s*(Stopping|Grace)\b", RegexOptions.Compiled);

        // A parameter that carries the stop token.
        static readonly Regex StopTokenParameter = new(@"^\s*CancellationToken\s+stopToken\s*$", RegexOptions.Compiled);

        // A service's catch that turns a cancellation into an error, ending the service with a failure, and the catch that must
        // come immediately before it, which rethrows a stop's cancellation as itself.
        static readonly Regex CancellationWrap = new(@"\bcatch\s*\(\s*OperationCanceledException\s*\)\s*\{", RegexOptions.Compiled);
        static readonly Regex StopRethrowCatchHeader = new(@"\bcatch\s*\(\s*OperationCanceledException\s+(\w+)\s*\)\s*when\s*\(\s*AdapterStopTokens\s*\.\s*IsStop\s*\(\s*\1\s*,\s*(stopToken|stoppingToken)\s*,\s*adapterStopTokens\s*\)\s*\)\s*$", RegexOptions.Compiled);

        sealed record PolicyCall(string File, int Line, string Method, IReadOnlyList<string> Arguments, int ActionStart, int ActionEnd)
        {
            public override string ToString() => $"{File}:{Line} ({Method})";
        }

        sealed record MethodInfo(string Name, int Index, IReadOnlyList<string> Parameters, int BodyStart, int BodyEnd);

        [Fact]
        public void EveryPolicyExecuteAsyncInTheAPIAdapter_IsGivenTheStopToken_ExceptTheNamedExemptions()
        {
            var calls = FindPolicyCalls(Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter"));
            var exemptCalls = calls.Where(IsExempt).ToList();

            // The scan must see the calls it guards: one per exemption, and the many others.
            foreach (var exemption in Exemptions)
            {
                var matches = exemptCalls.Count(call => Path.GetFileName(call.File) == exemption.File && call.Method == exemption.Method);
                Assert.True(matches == 1, $"The exemption for {exemption.File} {exemption.Method} matched {matches} policy calls instead of 1.");
            }
            Assert.True(calls.Count == ExpectedPolicyCallCount, $"The scan found {calls.Count} policy calls, not {ExpectedPolicyCallCount}. If a call was added or removed, check that it is given the stop token and update {nameof(ExpectedPolicyCallCount)}; otherwise the scan may no longer recognise them.");
            Assert.Single(calls, IsGraceCall);

            var callsWithoutTheStopToken = calls
                .Where(call => !IsExempt(call) && TokenOf(call) != (IsGraceCall(call) ? GraceCall.Token : "stopToken"))
                .Select(call => $"{call}: {TokenOf(call) ?? "(no token)"}")
                .ToList();
            Assert.True(callsWithoutTheStopToken.Count == 0, "These policy calls are not given the stop token (or, in the DVIR delete, the grace token), so a stop can't end their retries:" + Environment.NewLine + string.Join(Environment.NewLine, callsWithoutTheStopToken));
        }

        [Fact]
        public void EveryCatchAllInAPolicyActionOnAnIterationPath_LetsAStopPassThrough()
        {
            var calls = FindPolicyCalls(Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter")).Where(call => !IsExempt(call)).ToList();
            var (catchAlls, unfiltered) = ScanCatchAlls(calls.Select(call => (call, BlankCommentsAndLiterals(File.ReadAllText(Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter", call.File))))));
            // The catches without the filter first, so that a new one is named rather than only counted.
            Assert.True(unfiltered.Count == 0, "These catches would log a stop's cancellation as an error: give each a variable and the filter when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))." + Environment.NewLine + string.Join(Environment.NewLine, unfiltered));
            Assert.True(catchAlls.Count == ExpectedIterationPathCatchAllCount, $"The scan found {catchAlls.Count} catches of every exception in the actions of the policy calls on iteration paths, not {ExpectedIterationPathCatchAllCount}. If one was added or removed, check its filter and update {nameof(ExpectedIterationPathCatchAllCount)}.");
        }

        [Fact]
        public void TheStopTokenGoesOnlyToPoliciesWaitsAndStopChecks()
        {
            var projectDirectory = Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter");
            var misuses = new List<string>();
            var uses = 0;
            foreach (var (file, source) in SourceFiles(projectDirectory))
            {
                var code = BlankCommentsAndLiterals(source);
                var methods = FindMethods(code, source);
                foreach (Match use in StopTokenUse.Matches(code))
                {
                    uses++;
                    if (!IsAllowedStopTokenUse(code, source, methods, use))
                    {
                        var line = code.Take(use.Index).Count(character => character == '\n') + 1;
                        misuses.Add($"{file}:{line}: {source.Split('\n')[line - 1].Trim()}");
                    }
                }
            }
            Assert.True(uses > 500, $"The scan found only {uses} uses of the stop token: it may no longer recognise them.");
            Assert.True(misuses.Count == 0, "The stop token's source may be read only into the stop token's declaration, and the stop token may go only to a policy's ExecuteAsync, a wait (Task.Delay, WaitAsync, the awaiter), ThrowIfCancellationRequested, IsCancellationRequested, AdapterStopTokens.IsStop, IsStopOrGraceEnd or IsStopping, a call of the MyGeotab API helper (myGeotabAPIHelper.GetAsync, GetFeedAsync, AddAsync, SetAsync, GetVersionInformationAsync or AuthenticateMyGeotabApiAsync), and a method declared with a stopToken parameter. Anything else may reach a database command, which a stop must not cancel:" + Environment.NewLine + string.Join(Environment.NewLine, misuses));
        }

        [Fact]
        public void NoCallInTheServices_IsGivenATokenThatCancelsNothing_OutsideStartAsync()
        {
            var servicesDirectory = Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter", "Services");
            var found = new List<string>();
            foreach (var (file, source) in SourceFiles(servicesDirectory))
            {
                var code = BlankCommentsAndLiterals(source);
                var methods = FindMethods(code, source);
                foreach (var (index, argument) in AllCallArguments(code, source))
                {
                    if (!NoTokenArgument.IsMatch(argument))
                    {
                        continue;
                    }
                    var method = methods.LastOrDefault(declaration => declaration.Index < index)?.Name ?? "(none)";
                    if (method != "StartAsync")
                    {
                        var line = code.Take(index).Count(character => character == '\n') + 1;
                        found.Add($"{file}:{line} ({method}): {argument}");
                    }
                }
            }
            Assert.True(found.Count == 0, "Outside StartAsync, a service gives no call a token that cancels nothing: a helper that takes the stop token must be given it." + Environment.NewLine + string.Join(Environment.NewLine, found));
        }

        [Fact]
        public void BothDatabaseObjectCachesPolicyCalls_PassAToken()
        {
            var calls = FindPolicyCalls(Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter.Database", "Caches"));
            Assert.True(calls.Count == ExpectedCachePolicyCallCount, $"The scan found {calls.Count} policy calls in the database object caches, not {ExpectedCachePolicyCallCount}.");
            var callsWithoutAToken = calls.Where(call => TokenOf(call) == null || NoTokenArgument.IsMatch(TokenOf(call))).Select(call => call.ToString()).ToList();
            Assert.True(callsWithoutAToken.Count == 0, "These cache policy calls pass no cancellation token, so a stop can't end their retries:" + Environment.NewLine + string.Join(Environment.NewLine, callsWithoutAToken));
        }

        [Fact]
        public void TheAdapterStopSignalInTheServices_GoesOnlyIntoTheStopTokenAndStopChecks_AndTheGraceTokenOnlyIntoTheDVIRDelete()
        {
            var servicesDirectory = Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter", "Services");
            var misuses = new List<string>();
            var uses = 0;
            foreach (var (file, source) in SourceFiles(servicesDirectory))
            {
                var code = BlankCommentsAndLiterals(source);
                var methods = FindMethods(code, source);
                foreach (Match use in AdapterStopSignalUse.Matches(code))
                {
                    uses++;
                    if (!IsAllowedAdapterStopSignalUse(file, code, source, methods, use))
                    {
                        var line = code.Take(use.Index).Count(character => character == '\n') + 1;
                        misuses.Add($"{file}:{line}: {source.Split('\n')[line - 1].Trim()}");
                    }
                }
            }
            Assert.True(uses > 30, $"The scan found only {uses} uses of the adapter's stop signal and grace token in the services: it may no longer recognise them.");
            Assert.True(misuses.Count == 0, "In the services, the adapter's stop signal may go only into the stop token's linked source and to AdapterStopTokens.IsStop, IsStopOrGraceEnd or IsStopping, and the grace token only there and to the DVIR delete's policy and command source. Anything else may reach a database command, which a stop must not cancel:" + Environment.NewLine + string.Join(Environment.NewLine, misuses));
        }

        [Fact]
        public void EveryCallOfAMethodWithAStopTokenParameter_IsGivenTheStopToken_OutsideStartAsync()
        {
            var projectDirectory = Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter");
            var calls = 0;
            var found = new List<string>();
            foreach (var (file, source) in SourceFiles(projectDirectory))
            {
                var code = BlankCommentsAndLiterals(source);
                var methods = FindMethods(code, source);
                var carriers = methods
                    .Select(method => (Method: method, Position: method.Parameters.ToList().FindIndex(parameter => StopTokenParameter.IsMatch(parameter))))
                    .Where(carrier => carrier.Position >= 0)
                    .ToList();
                if (carriers.Count == 0)
                {
                    continue;
                }
                var declarationNames = MethodDeclaration.Matches(code).Select(declaration => declaration.Groups[1].Index).ToHashSet();
                foreach (var name in carriers.Select(carrier => carrier.Method.Name).Distinct())
                {
                    // A call on this object: the name, not after a dot, then any type arguments and the argument list.
                    foreach (Match call in Regex.Matches(code, @"(?<![\w.])" + Regex.Escape(name) + @"\s*(?:<[\w\s,<>]*>)?\s*\("))
                    {
                        if (declarationNames.Contains(call.Index))
                        {
                            continue;
                        }
                        var caller = methods.LastOrDefault(declaration => declaration.Index < call.Index)?.Name ?? "(none)";
                        if (caller == "StartAsync")
                        {
                            continue;
                        }
                        var arguments = SplitArgumentRanges(code, call.Index + call.Length - 1).Select(range => source[range.Start..range.End].Trim()).Where(argument => argument.Length != 0).ToList();
                        var line = code.Take(call.Index).Count(character => character == '\n') + 1;
                        calls++;
                        // The overloads of that name that take as many arguments, and the stop token's position in each.
                        foreach (var position in carriers.Where(carrier => carrier.Method.Name == name && carrier.Method.Parameters.Count >= arguments.Count && carrier.Position < arguments.Count).Select(carrier => carrier.Position).Distinct())
                        {
                            if (arguments[position] != "stopToken")
                            {
                                found.Add($"{file}:{line} ({caller}): {name} given {arguments[position]} for its stopToken");
                            }
                        }
                    }
                }
            }
            Assert.True(calls > 30, $"The scan found only {calls} calls of methods with a stopToken parameter: it may no longer recognise them.");
            Assert.True(found.Count == 0, "Outside StartAsync, a method declared with a stopToken parameter must be given the stop token there, not the stopping token or another: a stop would otherwise not end its waits and retries." + Environment.NewLine + string.Join(Environment.NewLine, found));
        }

        [Fact]
        public void EveryServiceCatchThatTurnsACancellationIntoAnError_ComesRightAfterACatchThatRethrowsAStop()
        {
            var servicesDirectory = Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter", "Services");
            var wraps = 0;
            var unguarded = new List<string>();
            foreach (var (file, source) in SourceFiles(servicesDirectory))
            {
                var code = BlankCommentsAndLiterals(source);
                foreach (Match wrap in CancellationWrap.Matches(code))
                {
                    var blockOpen = wrap.Index + wrap.Length - 1;
                    var blockClose = SplitArgumentRanges(code, blockOpen)[^1].End;
                    if (!Regex.IsMatch(code[blockOpen..blockClose], @"\bthrow\s+new\s+Exception\s*\("))
                    {
                        continue;
                    }
                    wraps++;
                    if (!FollowsAStopRethrowCatch(code, wrap.Index))
                    {
                        var line = code.Take(wrap.Index).Count(character => character == '\n') + 1;
                        unguarded.Add($"{file}:{line}");
                    }
                }
            }
            Assert.True(wraps == ExpectedServiceCancellationWrapCount, $"The scan found {wraps} service catches that turn a cancellation into an error, not {ExpectedServiceCancellationWrapCount}. If one was added or removed, check that a stop is rethrown before it and update {nameof(ExpectedServiceCancellationWrapCount)}.");
            Assert.True(unguarded.Count == 0, "These catches turn a stop's cancellation into an error that fails the service: put catch (OperationCanceledException ex) when (AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens)) { ... throw; } immediately before each." + Environment.NewLine + string.Join(Environment.NewLine, unguarded));
        }

        /// <summary>
        /// Every service's stop token comes from its stopping token linked with the adapter's stop signal. A source linked with
        /// the stopping token alone passes every other rule, but a stop would then reach the service's waits and retries only
        /// when the host stops that service, after the services stopped before it.
        /// </summary>
        [Fact]
        public void EveryStopTokenSource_LinksTheStoppingTokenWithTheAdapterStopSignal()
        {
            var projectDirectory = Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter");
            var declarations = 0;
            var others = new List<string>();
            foreach (var (file, source) in SourceFiles(projectDirectory))
            {
                var code = BlankCommentsAndLiterals(source);
                foreach (Match assignment in StopTokenSourceAssignment.Matches(code))
                {
                    declarations++;
                    // The statement: from the start of its line to its semicolon. It is compared with all whitespace removed, so that
                    // a declaration wrapped over several lines matches too.
                    var start = code.LastIndexOf('\n', assignment.Index) + 1;
                    var end = code.IndexOf(';', assignment.Index);
                    var statement = Regex.Replace(code[start..(end < 0 ? code.Length : end + 1)], @"\s+", " ").Trim();
                    if (Regex.Replace(statement, @"\s+", "") != Regex.Replace(StopTokenSourceDeclaration, @"\s+", ""))
                    {
                        var line = code.Take(assignment.Index).Count(character => character == '\n') + 1;
                        others.Add($"{file}:{line}: {statement}");
                    }
                }
            }
            // The other forms first, so that a changed one is named rather than only counted.
            Assert.True(others.Count == 0, $"The stop token's source must be declared exactly as {StopTokenSourceDeclaration} and never assigned again, so that a stop ends the service's waits and retries whichever service the host stops first:" + Environment.NewLine + string.Join(Environment.NewLine, others));
            Assert.True(declarations == ExpectedStopTokenSourceDeclarationCount, $"The scan found {declarations} declarations of the stop token's source, not {ExpectedStopTokenSourceDeclarationCount}. If a service was added or removed, check its declaration and update {nameof(ExpectedStopTokenSourceDeclarationCount)}.");
        }

        /// <summary>
        /// The scans themselves, on a sample: policy calls are found whatever their formatting, their arguments are split at
        /// top-level commas only, and the stop token is allowed where it may go and flagged anywhere else, here a repository
        /// call, a linked token source, an argument passed where the callee has no stopToken parameter, and the source's
        /// token read anywhere but into the stop token's declaration.
        /// </summary>
        [Fact]
        public void TheScans_FindPolicyCalls_AndTellAllowedStopTokenUsesFromOthers()
        {
            const string source = """
                class Sample
                {
                    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
                    {
                        using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);
                        var stopToken = stopTokenSource.Token;
                        while (!stopToken.IsCancellationRequested)
                        {
                            await awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(stopToken);
                            stopToken.ThrowIfCancellationRequested();
                            await somePolicy.ExecuteAsync(async (pollyContext, _) =>
                            {
                                var text = "a ( string, with ) commas, stopToken";
                                // A comment ( with, a ) comma and stopToken.
                                try { await repo.ExecuteAsync(text, null, stopToken); }
                                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens)) { throw; }
                            }, new Context(), stopToken);
                            await HelperAsync(cancellationTokenSource, stopToken);
                            await HelperAsync(stopToken, cancellationTokenSource);
                            var pair = await TupleHelperAsync(stopToken);
                            using var commandSource = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                            using var otherSource = CancellationTokenSource.CreateLinkedTokenSource(stopTokenSource.Token);
                            await Task.Delay(1000, stopToken);
                            var rules = await myGeotabAPIHelper.GetAsync<Rule>(new RuleSearch(), 30, stopToken);
                            var rows = await repo.QueryAsync<Row>(text, stopToken);
                            await otherPolicy .ExecuteAsync( async pollyContext => { await DoAsync(@"verbatim "" ) ,", $"{1, 3}"); }, new Context());
                        }
                    }

                    async Task HelperAsync(CancellationTokenSource cancellationTokenSource, CancellationToken stopToken)
                    {
                        await Task.Delay(1, CancellationToken.None);
                    }

                    async Task<(int First, int Second)> TupleHelperAsync(CancellationToken stopToken)
                    {
                        await Task.Delay(1, stopToken);
                        return (1, 2);
                    }
                }
                """;

            var calls = FindPolicyCallsInSource("Sample.cs", source);

            Assert.Equal(2, calls.Count);
            Assert.Equal("ExecuteAsync", calls[0].Method);
            Assert.Equal(3, calls[0].Arguments.Count);
            Assert.Equal("stopToken", TokenOf(calls[0]));
            Assert.Null(TokenOf(calls[1]));
            Assert.Contains("catch (Exception ex)", source[calls[0].ActionStart..calls[0].ActionEnd]);

            var code = BlankCommentsAndLiterals(source);
            var methods = FindMethods(code, source);
            Assert.Equal(["ExecuteAsync", "HelperAsync", "TupleHelperAsync"], methods.Select(method => method.Name));
            var flagged = StopTokenUse.Matches(code)
                .Where(use => !IsAllowedStopTokenUse(code, source, methods, use))
                .Select(use => source.Split('\n')[code.Take(use.Index).Count(character => character == '\n')].Trim())
                .ToList();
            Assert.Equal(
                [
                    "try { await repo.ExecuteAsync(text, null, stopToken); }",
                    "await HelperAsync(stopToken, cancellationTokenSource);",
                    "using var commandSource = CancellationTokenSource.CreateLinkedTokenSource(stopToken);",
                    "using var otherSource = CancellationTokenSource.CreateLinkedTokenSource(stopTokenSource.Token);",
                    "var rows = await repo.QueryAsync<Row>(text, stopToken);",
                ],
                flagged);
            Assert.Equal(["CancellationToken.None"], AllCallArguments(code, source).Select(argument => argument.Argument).Where(argument => NoTokenArgument.IsMatch(argument)));
        }

        /// <summary>
        /// The catch scan on an action passed as a local delegate, by a write and by its recovery: both calls' action is the
        /// delegate's, its catch is counted once and passes with the filter, and it is flagged without the filter, as is an
        /// action whose declaration can't be found.
        /// </summary>
        [Fact]
        public void TheCatchScan_ReadsAnActionPassedAsALocalDelegate_CountsItsCatchOnce_AndChecksItsFilter()
        {
            const string source = """
                class Sample
                {
                    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
                    {
                        while (!stopToken.IsCancellationRequested)
                        {
                            Func<Context, CancellationToken, Task> persistAsync = async (pollyContext, _) =>
                            {
                                try { await WriteAsync(); }
                                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens)) { throw; }
                            };
                            try
                            {
                                await somePolicy.ExecuteAsync(persistAsync, new Context(), stopToken);
                            }
                            catch (Exception exception) when (IsDuplicate(exception))
                            {
                                await somePolicy.ExecuteAsync(persistAsync, new Context(), stopToken);
                            }
                        }
                    }
                }
                """;

            List<string> Unfiltered(string sample, out int catchAllCount)
            {
                var code = BlankCommentsAndLiterals(sample);
                var (catchAlls, unfiltered) = ScanCatchAlls(FindPolicyCallsInSource("Sample.cs", sample).Select(call => (call, code)));
                catchAllCount = catchAlls.Count;
                return unfiltered;
            }

            var calls = FindPolicyCallsInSource("Sample.cs", source);
            Assert.Equal(2, calls.Count);
            Assert.All(calls, call => Assert.Contains("catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))", source[call.ActionStart..call.ActionEnd]));
            Assert.All(calls, call => Assert.Equal("stopToken", TokenOf(call)));
            Assert.Empty(Unfiltered(source, out var count));
            Assert.Equal(1, count);

            var filterDropped = source.Replace(" when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))", "");
            var declarationMissing = source.Replace("Func<Context, CancellationToken, Task> persistAsync =", "Func<Context, CancellationToken, Task> otherAsync =");
            Assert.All(new[] { filterDropped, declarationMissing }, mutant => Assert.NotEqual(source, mutant));
            Assert.Equal(["Sample.cs:14 (ExecuteAsync): catch (ex)"], Unfiltered(filterDropped, out count));
            Assert.Equal(1, count);
            Assert.Equal(2, Unfiltered(declarationMissing, out _).Count);
        }

        static bool IsExempt(PolicyCall call) => Exemptions.Any(exemption => Path.GetFileName(call.File) == exemption.File && call.Method == exemption.Method);

        static bool IsGraceCall(PolicyCall call) => Path.GetFileName(call.File) == GraceCall.File && call.Method == GraceCall.Method;

        /// <summary>
        /// The catches of every exception in the actions of <paramref name="calls"/>, each given with the code of its call's
        /// file, and those of them without the filter that lets a stop pass through. A catch in an action that two calls pass
        /// (a local delegate) is counted once; an action passed as a name whose declaration the scan can't find is listed
        /// with the unfiltered ones, since its catches can't be checked.
        /// </summary>
        static (List<string> CatchAlls, List<string> Unfiltered) ScanCatchAlls(IEnumerable<(PolicyCall Call, string Code)> calls)
        {
            var catchAlls = new List<string>();
            var unfiltered = new List<string>();
            var seen = new HashSet<(string File, int Position)>();
            foreach (var (call, code) in calls)
            {
                var action = code[call.ActionStart..call.ActionEnd].Trim();
                if (Regex.IsMatch(action, @"^\w+$"))
                {
                    unfiltered.Add($"{call}: an action passed as {action}, whose declaration the scan can't find, so its catches can't be checked");
                    continue;
                }
                foreach (Match catchAll in CatchAll.Matches(code[call.ActionStart..call.ActionEnd]))
                {
                    if (!seen.Add((call.File, call.ActionStart + catchAll.Index)))
                    {
                        continue;
                    }
                    catchAlls.Add(call.ToString());
                    if (!catchAll.Groups[1].Success)
                    {
                        unfiltered.Add($"{call}: a catch without a variable, which can't carry the filter");
                        continue;
                    }
                    var variable = catchAll.Groups[1].Value;
                    var after = code[(call.ActionStart + catchAll.Index + catchAll.Length)..];
                    var predicate = IsGraceCall(call) ? "IsStopOrGraceEnd" : "IsStop";
                    var filter = new Regex(@"^\s*when\s*\(\s*!\s*AdapterStopTokens\." + predicate + @"\s*\(\s*" + variable + @"\s*,\s*stopToken\s*,\s*adapterStopTokens\s*\)\s*\)");
                    if (!filter.IsMatch(after))
                    {
                        unfiltered.Add($"{call}: catch ({variable})");
                    }
                }
            }
            return (catchAlls, unfiltered);
        }

        /// <summary>
        /// The token the call passes, its whitespace normalised, or null if it uses an overload without one. Polly's overloads
        /// that take a token have it third, after the action and the context.
        /// </summary>
        static string TokenOf(PolicyCall call) => call.Arguments.Count < 3 ? null : Regex.Replace(call.Arguments[2], @"\s+", " ").Trim();

        /// <summary>
        /// Whether a use of the stop token, or of its source, is one the rules allow: the source's own declaration, and its
        /// <c>Token</c> read only into the stop token's declaration; the stop token's own declaration, a stop check, a
        /// method's parameter, or an argument to a policy's ExecuteAsync (as the token), a wait, <c>AdapterStopTokens.IsStop</c>,
        /// <c>IsStopOrGraceEnd</c> or <c>IsStopping</c>, a call of the MyGeotab API helper (<see cref="MyGeotabCallCallee"/>), or a
        /// method of the same file that declares a stopToken parameter in that position.
        /// </summary>
        static bool IsAllowedStopTokenUse(string code, string source, IReadOnlyList<MethodDeclarationInfo> methods, Match use)
        {
            // Only the text near the use matters; a bounded window keeps the scan fast.
            var before = code[Math.Max(0, use.Index - 200)..use.Index];
            var after = code[(use.Index + use.Length)..Math.Min(code.Length, use.Index + use.Length + 200)];
            if (use.Groups[1].Success)
            {
                // The source's token passed anywhere else would escape the rules below for the stop token.
                return (Regex.IsMatch(before, @"\busing\s+var\s+$") && Regex.IsMatch(after, @"^\s*=\s*CancellationTokenSource\s*\.\s*CreateLinkedTokenSource\s*\("))
                    || (Regex.IsMatch(before, @"\bvar\s+stopToken\s*=\s*$") && Regex.IsMatch(after, @"^\s*\.\s*Token\s*;"));
            }
            if ((Regex.IsMatch(before, @"\bvar\s+$") && Regex.IsMatch(after, @"^\s*=\s*stopTokenSource\s*\.\s*Token\s*;"))
                || Regex.IsMatch(after, @"^\s*\.\s*(ThrowIfCancellationRequested\s*\(\s*\)|IsCancellationRequested\b)")
                || (Regex.IsMatch(before, @"\bCancellationToken\s+$") && Regex.IsMatch(after, @"^\s*[,)]")))
            {
                return true;
            }

            var (callee, argumentIndex, argument) = EnclosingCall(code, source, use.Index);
            if (callee == null || argument != "stopToken")
            {
                return false;
            }
            if (WaitOrStopCheckCallee.IsMatch(callee) || MyGeotabCallCallee.IsMatch(callee))
            {
                return true;
            }
            if (Regex.IsMatch(callee, @"^\w*[Pp]olicy\w*\.ExecuteAsync$") && argumentIndex == 2)
            {
                return true;
            }
            return !callee.Contains('.')
                && methods.Any(method => method.Name == callee && method.Parameters.Count > argumentIndex && Regex.IsMatch(method.Parameters[argumentIndex], @"^\s*CancellationToken\s+stopToken\s*$"));
        }

        /// <summary>
        /// Whether a use of the adapter's stop signal or grace token in a service is one the rules allow: an argument to
        /// <c>AdapterStopTokens.IsStop</c>, <c>IsStopOrGraceEnd</c> or <c>IsStopping</c>; the stop signal as the second token of the stop token's
        /// source, <c>using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);</c>;
        /// or, in the DVIR delete (<see cref="GraceCall"/>) only, the grace token as its policy's token or as the only token of
        /// its command's linked source.
        /// </summary>
        static bool IsAllowedAdapterStopSignalUse(string file, string code, string source, IReadOnlyList<MethodDeclarationInfo> methods, Match use)
        {
            var (callee, argumentIndex, argument) = EnclosingCall(code, source, use.Index);
            if (callee == null || argument == null || Regex.Replace(argument, @"\s+", "") != Regex.Replace(use.Value, @"\s+", ""))
            {
                return false;
            }
            if (callee is "AdapterStopTokens.IsStop" or "AdapterStopTokens.IsStopOrGraceEnd" or "AdapterStopTokens.IsStopping")
            {
                return true;
            }
            var before = code[Math.Max(0, use.Index - 200)..use.Index];
            var after = code[(use.Index + use.Length)..Math.Min(code.Length, use.Index + use.Length + 200)];
            if (use.Groups[1].Value == "Stopping")
            {
                return Regex.IsMatch(before, @"\busing\s+var\s+stopTokenSource\s*=\s*CancellationTokenSource\s*\.\s*CreateLinkedTokenSource\s*\(\s*stoppingToken\s*,\s*$")
                    && Regex.IsMatch(after, @"^\s*\)\s*;");
            }
            var method = methods.LastOrDefault(declaration => declaration.Index < use.Index)?.Name;
            return Path.GetFileName(file) == GraceCall.File && method == GraceCall.Method
                && ((Regex.IsMatch(callee, @"^\w*[Pp]olicy\w*\.ExecuteAsync$") && argumentIndex == 2)
                    || (callee == "CancellationTokenSource.CreateLinkedTokenSource" && argumentIndex == 0 && Regex.IsMatch(after, @"^\s*\)")));
        }

        /// <summary>
        /// Whether the catch at <paramref name="catchIndex"/> comes immediately after a catch of a stop's cancellation
        /// (<see cref="StopRethrowCatchHeader"/>) whose block rethrows it.
        /// </summary>
        static bool FollowsAStopRethrowCatch(string code, int catchIndex)
        {
            var blockClose = catchIndex - 1;
            while (blockClose >= 0 && char.IsWhiteSpace(code[blockClose]))
            {
                blockClose--;
            }
            if (blockClose < 0 || code[blockClose] != '}')
            {
                return false;
            }
            var depth = 0;
            for (var blockOpen = blockClose; blockOpen >= 0; blockOpen--)
            {
                if (code[blockOpen] == '}')
                {
                    depth++;
                }
                else if (code[blockOpen] == '{' && --depth == 0)
                {
                    return StopRethrowCatchHeader.IsMatch(code[Math.Max(0, blockOpen - 300)..blockOpen])
                        && Regex.IsMatch(code[blockOpen..blockClose], @"\bthrow\s*;");
                }
            }
            return false;
        }

        /// <summary>
        /// The call whose argument list holds the position <paramref name="index"/>: its callee (a dotted name, without any type arguments), the index of
        /// the argument, and that argument's text, trimmed. All null or -1 if the position is in no argument list.
        /// </summary>
        static (string Callee, int ArgumentIndex, string Argument) EnclosingCall(string code, string source, int index)
        {
            var depth = 0;
            for (var position = index - 1; position >= 0; position--)
            {
                switch (code[position])
                {
                    case ')':
                    case ']':
                    case '}':
                        depth++;
                        break;
                    case '[':
                    case '{':
                        if (depth == 0)
                        {
                            return (null, -1, null);
                        }
                        depth--;
                        break;
                    case ';':
                        if (depth == 0)
                        {
                            return (null, -1, null);
                        }
                        break;
                    case '(':
                        if (depth > 0)
                        {
                            depth--;
                            break;
                        }
                        var callee = Regex.Match(code[Math.Max(0, position - 200)..position], @"([\w.]+)\s*(?:<[^<>()]*(?:<[^<>()]*>[^<>()]*)*>\s*)?$");
                        if (!callee.Success)
                        {
                            return (null, -1, null);
                        }
                        var ranges = SplitArgumentRanges(code, position);
                        var argumentIndex = ranges.FindIndex(range => range.Start <= index && index < range.End);
                        var argument = argumentIndex < 0 ? null : source[ranges[argumentIndex].Start..ranges[argumentIndex].End].Trim();
                        return (Regex.Replace(callee.Groups[1].Value, @"\s+", ""), argumentIndex, argument);
                }
            }
            return (null, -1, null);
        }

        /// <summary>
        /// Every argument of every call, and every parameter of every declaration, with its position: the top-level parts of
        /// each parenthesised list that follows a name, other than a statement keyword's.
        /// </summary>
        static IEnumerable<(int Index, string Argument)> AllCallArguments(string code, string source)
        {
            var keywords = new HashSet<string> { "if", "while", "for", "foreach", "switch", "catch", "using", "when", "lock", "return", "await", "nameof", "typeof", "sizeof", "default" };
            for (var position = 0; position < code.Length; position++)
            {
                if (code[position] != '(')
                {
                    continue;
                }
                var precedingText = code[Math.Max(0, position - 200)..position];
                var name = Regex.Match(precedingText, @"([\w>\]])\s*$");
                var word = Regex.Match(precedingText, @"(\w+)\s*$");
                if (!name.Success || (word.Success && keywords.Contains(word.Groups[1].Value)))
                {
                    continue;
                }
                foreach (var (start, end) in SplitArgumentRanges(code, position))
                {
                    var argument = source[start..end].Trim();
                    if (argument.Length != 0)
                    {
                        yield return (start, argument);
                    }
                }
            }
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
        /// The project's C# files outside bin and obj, by path relative to <paramref name="projectDirectory"/>, with their text.
        /// </summary>
        static IEnumerable<(string File, string Source)> SourceFiles(string projectDirectory)
        {
            foreach (var file in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories))
            {
                var relativePath = Path.GetRelativePath(projectDirectory, file);
                var firstFolder = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (firstFolder.Equals("bin", StringComparison.OrdinalIgnoreCase) || firstFolder.Equals("obj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                yield return (relativePath, File.ReadAllText(file));
            }
        }

        static List<PolicyCall> FindPolicyCalls(string projectDirectory)
        {
            return SourceFiles(projectDirectory).SelectMany(file => FindPolicyCallsInSource(file.File, file.Source)).ToList();
        }

        static List<PolicyCall> FindPolicyCallsInSource(string file, string source)
        {
            // Matched against a copy whose comments and literals are blanked, so that only code is matched; positions are kept.
            var code = BlankCommentsAndLiterals(source);
            var methods = FindMethods(code, source);
            var calls = new List<PolicyCall>();
            foreach (Match match in PolicyExecuteCall.Matches(code))
            {
                var openParenthesis = match.Index + match.Length - 1;
                var ranges = SplitArgumentRanges(code, openParenthesis);
                var arguments = ranges.Select(range => source[range.Start..range.End]).ToList();
                var declaration = methods.LastOrDefault(candidate => candidate.Index < match.Index);
                var method = declaration?.Name ?? "(none)";
                var line = code.Take(match.Index).Count(character => character == '\n') + 1;
                // An action passed as a local delegate: the action scanned is the one assigned in its declaration.
                var action = LocalDelegateAction(code, code[ranges[0].Start..ranges[0].End].Trim(), declaration?.Index ?? 0, match.Index) ?? ranges[0];
                calls.Add(new PolicyCall(file, line, method, arguments, action.Start, action.End));
            }
            return calls;
        }

        /// <summary>
        /// The position of the action assigned to the local <paramref name="name"/> (declared with its delegate type or
        /// <c>var</c>) by the last declaration of it between <paramref name="methodIndex"/> and <paramref name="callIndex"/>:
        /// from just after the '=' to the ';' that ends the declaration. Null when <paramref name="name"/> is not a plain name
        /// or no such declaration is found.
        /// </summary>
        static (int Start, int End)? LocalDelegateAction(string code, string name, int methodIndex, int callIndex)
        {
            if (!Regex.IsMatch(name, @"^\w+$"))
            {
                return null;
            }
            var declaration = new Regex(@"(?:\bvar|>)\s+" + Regex.Escape(name) + @"\s*=(?![=>])").Matches(code[..callIndex]).LastOrDefault(match => match.Index > methodIndex);
            if (declaration == null)
            {
                return null;
            }
            var start = declaration.Index + declaration.Length;
            var depth = 0;
            for (var index = start; index < callIndex; index++)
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
                        depth--;
                        break;
                    case ';':
                        if (depth == 0)
                        {
                            return (start, index);
                        }
                        break;
                }
            }
            return null;
        }

        /// <summary>
        /// The method declarations in <paramref name="code"/>, in order: each one's name, position and parameters.
        /// </summary>
        static List<MethodDeclarationInfo> FindMethods(string code, string source)
        {
            return MethodDeclaration.Matches(code)
                .Select(match => new MethodDeclarationInfo(match.Groups[1].Value, match.Index,
                    SplitArgumentRanges(code, match.Index + match.Length - 1).Select(range => source[range.Start..range.End]).Where(parameter => parameter.Trim().Length != 0).ToList()))
                .ToList();
        }

        sealed record MethodDeclarationInfo(string Name, int Index, IReadOnlyList<string> Parameters);

        /// <summary>
        /// The positions of the arguments of the call whose opening parenthesis is at <paramref name="openParenthesis"/>,
        /// found at the top-level commas and the closing parenthesis in <paramref name="code"/>.
        /// </summary>
        static List<(int Start, int End)> SplitArgumentRanges(string code, int openParenthesis)
        {
            var ranges = new List<(int Start, int End)>();
            var depth = 0;
            var argumentStart = openParenthesis + 1;
            for (var index = openParenthesis; index < code.Length; index++)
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
                        depth--;
                        if (depth == 0)
                        {
                            ranges.Add((argumentStart, index));
                            return ranges;
                        }
                        break;
                    case ',':
                        if (depth == 1)
                        {
                            ranges.Add((argumentStart, index));
                            argumentStart = index + 1;
                        }
                        break;
                }
            }
            throw new InvalidOperationException($"The call at position {openParenthesis} has no closing parenthesis.");
        }

        /// <summary>
        /// Returns <paramref name="source"/> with its comments, strings and character literals replaced by spaces, keeping
        /// every position and line break. Interpolated strings are blanked whole, holes included: no policy call is written
        /// inside one.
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
