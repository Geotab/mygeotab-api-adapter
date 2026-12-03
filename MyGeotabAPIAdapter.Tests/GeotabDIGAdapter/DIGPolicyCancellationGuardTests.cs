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
    /// Guards the Geotab DIG Adapter's source against a retry policy run without a cancellation token. The database
    /// policies retry for as long as the database stays unreachable, so a call that gives its policy no token can't be
    /// ended by a stop: the stop then waits out the host's shutdown timeout and the process ends with an error. Every
    /// <c>.ExecuteAsync(</c> on a policy in the GeotabDIGAdapter project must pass a token, not <c>default</c> or
    /// <c>CancellationToken.None</c>, except in the methods named in <see cref="Exemptions"/>.
    /// </summary>
    public class DIGPolicyCancellationGuardTests
    {
        /// <summary>
        /// The methods whose policy calls may run without a token, by file name and method name, with the reason. Each must
        /// hold exactly one such call, so that an exemption can't outlive the call it was made for.
        /// </summary>
        static readonly (string File, string Method, string Reason)[] Exemptions =
        [
            ("DatabaseMaintenanceService.cs", "StartAsync", "start-up: a stop during start-up behaves as before"),
            ("DeviceDIGReadinessService.cs", "StartAsync", "start-up: a stop during start-up behaves as before"),
            ("DeviceProvisioningService.cs", "StartAsync", "start-up: a stop during start-up behaves as before"),
            ("DeviceSubscriptionService.cs", "StartAsync", "start-up: a stop during start-up behaves as before"),
            ("InvalidRecordRetrievalService.cs", "StartAsync", "start-up: a stop during start-up behaves as before"),
            ("TelemetryDataService.cs", "StartAsync", "start-up: a stop during start-up behaves as before"),
            ("ServiceTracker.cs", "InitializeDbOServiceTrackingListAsync", "runs from the constructor, before the host starts"),
        ];

        // A call of ExecuteAsync on a variable, field or property whose name says it is a policy, including through ! or ?.
        static readonly Regex PolicyExecuteCall = new(@"\b(\w*[Pp]olicy\w*)\s*!?\s*\??\s*\.\s*ExecuteAsync\s*\(", RegexOptions.Compiled);

        // How many policy calls the DIG Adapter makes. Pinned, so that a call the scan stops recognising fails the test
        // instead of going unchecked: when you add or remove a policy call, check that it passes a token and update this.
        const int ExpectedPolicyCallCount = 51;

        // A method declaration: modifiers, a return type and a name followed by its parameter list.
        static readonly Regex MethodDeclaration = new(@"^[ \t]*(?:(?:public|private|protected|internal|static|async|override|virtual|sealed)\s+)+[\w<>\[\],.?\s]+?\s+(\w+)\s*\(", RegexOptions.Compiled | RegexOptions.Multiline);

        // Tokens that cancel nothing.
        static readonly string[] NoTokens = ["default", "default(CancellationToken)", "CancellationToken.None", "new CancellationToken()", "new CancellationToken(false)"];

        sealed record PolicyCall(string File, int Line, string Method, IReadOnlyList<string> Arguments)
        {
            public override string ToString() => $"{File}:{Line} ({Method})";
        }

        [Fact]
        public void EveryPolicyExecuteAsyncInTheDIGAdapter_PassesACancellationToken_ExceptTheNamedExemptions()
        {
            var calls = FindPolicyCalls(Path.Combine(FindRepositoryRoot(), "GeotabDIGAdapter"));
            var exemptCalls = calls.Where(IsExempt).ToList();

            // The scan must see the calls it guards: one per exemption, and the many others.
            foreach (var exemption in Exemptions)
            {
                var matches = exemptCalls.Count(call => Path.GetFileName(call.File) == exemption.File && call.Method == exemption.Method);
                Assert.True(matches == 1, $"The exemption for {exemption.File} {exemption.Method} matched {matches} policy calls instead of 1.");
            }
            Assert.True(calls.Count == ExpectedPolicyCallCount, $"The scan found {calls.Count} policy calls, not {ExpectedPolicyCallCount}. If a call was added or removed, check that it passes a token and update {nameof(ExpectedPolicyCallCount)}; otherwise the scan may no longer recognise them.");

            var callsWithoutAToken = calls
                .Where(call => !IsExempt(call) && !PassesAToken(call))
                .Select(call => $"{call}: {string.Join(", ", call.Arguments.Skip(1).Select(argument => argument.Trim()))}")
                .ToList();
            Assert.True(callsWithoutAToken.Count == 0, "These policy calls pass no cancellation token, so a stop can't end their retries:" + Environment.NewLine + string.Join(Environment.NewLine, callsWithoutAToken));
        }

        /// <summary>
        /// The scan itself: it finds each call whatever its formatting, splits its arguments at top-level commas only, and
        /// isn't misled by parentheses or commas in strings, characters or comments.
        /// </summary>
        [Fact]
        public void FindPolicyCalls_SplitsArgumentsAtTopLevelCommasOnly()
        {
            const string source = """
                class Sample
                {
                    async Task RunAsync(CancellationToken stopToken)
                    {
                        await somePolicy.ExecuteAsync(async (pollyContext, _) =>
                        {
                            var text = "a ( string, with ) commas";
                            var character = ')';
                            // A comment ( with, a ) comma.
                            await DoAsync(text, character);
                        }, new Context(), stopToken);
                        await otherPolicy .ExecuteAsync( async pollyContext => { await DoAsync(@"verbatim "" ) ,", $"{1, 3}", $"'{text.Replace("'", "''")}' ) ,"); }, new Context());
                    }
                }
                """;

            var calls = FindPolicyCallsInSource("Sample.cs", source);

            Assert.Equal(2, calls.Count);
            Assert.Equal("RunAsync", calls[0].Method);
            Assert.Equal(3, calls[0].Arguments.Count);
            Assert.Equal("stopToken", calls[0].Arguments[2].Trim());
            Assert.True(PassesAToken(calls[0]));
            Assert.Equal(2, calls[1].Arguments.Count);
            Assert.False(PassesAToken(calls[1]));
        }

        static bool IsExempt(PolicyCall call) => Exemptions.Any(exemption => Path.GetFileName(call.File) == exemption.File && call.Method == exemption.Method);

        /// <summary>
        /// Whether the call uses an overload that takes a token, with a token that can be cancelled. Polly's overloads that
        /// take a token have it third, after the action and the context.
        /// </summary>
        static bool PassesAToken(PolicyCall call)
        {
            if (call.Arguments.Count < 3)
            {
                return false;
            }
            var token = Regex.Replace(call.Arguments[2], @"\s+", " ").Trim();
            return !NoTokens.Contains(token, StringComparer.Ordinal);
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

        static List<PolicyCall> FindPolicyCalls(string projectDirectory)
        {
            var calls = new List<PolicyCall>();
            foreach (var file in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories))
            {
                var relativePath = Path.GetRelativePath(projectDirectory, file);
                var firstFolder = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (firstFolder.Equals("bin", StringComparison.OrdinalIgnoreCase) || firstFolder.Equals("obj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                calls.AddRange(FindPolicyCallsInSource(relativePath, File.ReadAllText(file)));
            }
            return calls;
        }

        static List<PolicyCall> FindPolicyCallsInSource(string file, string source)
        {
            // Matched against a copy whose comments and literals are blanked, so that only code is matched; positions are kept.
            var code = BlankCommentsAndLiterals(source);
            var methods = MethodDeclaration.Matches(code).Select(match => (match.Index, Name: match.Groups[1].Value)).ToList();
            var calls = new List<PolicyCall>();
            foreach (Match match in PolicyExecuteCall.Matches(code))
            {
                var openParenthesis = match.Index + match.Length - 1;
                var arguments = SplitArguments(code, source, openParenthesis);
                var method = methods.LastOrDefault(declaration => declaration.Index < match.Index).Name ?? "(none)";
                var line = code.Take(match.Index).Count(character => character == '\n') + 1;
                calls.Add(new PolicyCall(file, line, method, arguments));
            }
            return calls;
        }

        /// <summary>
        /// Splits the arguments of the call whose opening parenthesis is at <paramref name="openParenthesis"/>, finding the
        /// commas and the closing parenthesis in <paramref name="code"/> and taking the arguments' text from
        /// <paramref name="source"/>.
        /// </summary>
        static List<string> SplitArguments(string code, string source, int openParenthesis)
        {
            var arguments = new List<string>();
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
                            arguments.Add(source[argumentStart..index]);
                            return arguments;
                        }
                        break;
                    case ',':
                        if (depth == 1)
                        {
                            arguments.Add(source[argumentStart..index]);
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
