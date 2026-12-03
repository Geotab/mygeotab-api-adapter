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
    /// Guards the MyGeotab API Adapter's feed processors against losing a batch that was fetched but not written. Fetching a
    /// batch moves the feeder's feed version past it, so until the batch's last write returns, the batch must be marked as
    /// not yet committed: whatever then ends the iteration (a lost connection, a foreign key violation, any other failure the
    /// service survives), the next iteration rolls the feeder back to the feed version saved in the database and fetches the
    /// batch again. Each feed processor's loop must therefore set its rollback flag immediately before it fetches a batch,
    /// after the block that acts on the flag, and clear it immediately after its last write's policy call returns. The
    /// processors without a test of their own are pinned by this guard.
    /// </summary>
    public class FeedRollbackGuardTests
    {
        // How many feed processors fetch batches. Pinned, so that a processor the scan stops recognising fails the test instead
        // of going unchecked: when you add or remove one, check that it follows the rule above and update this.
        const int ExpectedFeedProcessorCount = 14;

        const string SetFlag = "feedVersionRollbackRequired = true;";
        const string ClearFlag = "feedVersionRollbackRequired = false;";

        // The rollback flag's declaration.
        static readonly Regex FlagDeclaration = new(@"\bbool\s+feedVersionRollbackRequired\b", RegexOptions.Compiled);

        // The loop: the service's ExecuteAsync method.
        static readonly Regex ExecuteAsyncDeclaration = new(@"\bprotected\s+override\s+async\s+Task\s+ExecuteAsync\s*\(", RegexOptions.Compiled);

        // A batch's fetch.
        static readonly Regex FetchCall = new(@"\.\s*GetFeedDataBatchAsync\s*\(", RegexOptions.Compiled);

        // The block that acts on the flag: it rolls the feeder back and clears the flag.
        static readonly Regex RollbackBlockHeader = new(@"\bif\s*\(\s*feedVersionRollbackRequired\s*==\s*true\s*\)\s*\{", RegexOptions.Compiled);

        // A call of ExecuteAsync on a variable, field or property whose name says it is a policy, including through ! or ?.
        static readonly Regex PolicyExecuteCall = new(@"\b(\w*[Pp]olicy\w*)\s*!?\s*\??\s*\.\s*ExecuteAsync\s*\(", RegexOptions.Compiled);

        // The text before a block's brace: a catch clause filtered with when, a catch clause of any kind, a try.
        static readonly Regex FilteredCatchHeader = new(@"^\s*catch\s*\(.*\)\s*when\s*\(.*\)\s*$", RegexOptions.Compiled | RegexOptions.Singleline);
        static readonly Regex CatchHeader = new(@"^\s*catch\b", RegexOptions.Compiled);
        static readonly Regex TryHeader = new(@"^\s*try\s*$", RegexOptions.Compiled);

        [Fact]
        public void EveryFeedProcessor_SetsTheRollbackFlagBeforeItsFetch_AndClearsItAfterItsLastWrite()
        {
            var servicesDirectory = Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter", "Services");
            var processors = Directory.EnumerateFiles(servicesDirectory, "*Processor2.cs")
                .Select(file => (File: Path.GetFileName(file), Source: File.ReadAllText(file)))
                .Where(processor => FetchCall.IsMatch(BlankCommentsAndLiterals(processor.Source)))
                .ToList();

            var problems = processors.SelectMany(processor => FlagDeclaration.IsMatch(BlankCommentsAndLiterals(processor.Source))
                ? FindProblems(processor.File, processor.Source)
                : new List<string> { $"{processor.File}: it fetches batches but keeps no rollback flag (bool feedVersionRollbackRequired)." }).ToList();

            // The problems first, so that a processor that breaks the rule is named rather than only counted.
            Assert.True(problems.Count == 0, $"A feed processor must set the rollback flag ({SetFlag}) immediately before the statement that fetches a batch, after the block that acts on the flag, and clear it ({ClearFlag}) immediately after its last write's policy call, in the same block (for a write recovered in a catch, immediately after the try statement). Otherwise a batch fetched but not written can be lost:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
            Assert.True(processors.Count == ExpectedFeedProcessorCount, $"The scan found {processors.Count} feed processors that fetch batches, not {ExpectedFeedProcessorCount}: {string.Join(", ", processors.Select(processor => processor.File))}. If one was added or removed, check that it follows the rule and update {nameof(ExpectedFeedProcessorCount)}.");
        }

        /// <summary>
        /// The scan itself, on a sample: it accepts the rule, written with spaces or tabs and with comments between the
        /// statements, and rejects the flag set too early, not set, or not cleared, a clear inside an <c>if</c>, and a clear between the fetch and the write. A policy
        /// call outside the loop is ignored.
        /// </summary>
        [Fact]
        public void TheScan_AcceptsTheRule_AndRejectsAMissingOrMisplacedSetOrClear()
        {
            const string source = """
                class SampleProcessor2
                {
                    bool feedVersionRollbackRequired = false;

                    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
                    {
                        while (true)
                        {
                            if (feedVersionRollbackRequired == true)
                            {
                                feeder.Rollback(saved);
                                feedVersionRollbackRequired = false;
                            }
                            buffer.Advance();
                            feedVersionRollbackRequired = true;

                            // A comment between the set and the fetch.
                            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
                            await somePolicy.ExecuteAsync(async (pollyContext, _) => { await StageAsync("a ; string"); }, new Context(), stopToken);
                            await somePolicy.ExecuteAsync(async (pollyContext, _) =>
                            {
                                try { await MergeAsync(); }
                                catch (Exception ex) { feedVersionRollbackRequired = true; throw; }
                            }, new Context(), stopToken);
                            /* A comment between the write and the clear. */
                            feedVersionRollbackRequired = false;
                            feeder.FeedResultData.Clear();
                        }
                    }

                    async Task HelperAsync()
                    {
                        await somePolicy.ExecuteAsync(async (pollyContext, _) => { await DoAsync(); }, new Context(), stopToken);
                    }
                }
                """;

            Assert.Empty(FindProblems("Sample.cs", source));
            Assert.Empty(FindProblems("Sample.cs", source.Replace("    ", "\t")));

            var setDropped = source.Replace("""
                            buffer.Advance();
                            feedVersionRollbackRequired = true;
                """, """
                            buffer.Advance();
                """);
            var setBeforeTheRollbackBlock = source
                .Replace("""
                            buffer.Advance();
                            feedVersionRollbackRequired = true;
                """, """
                            buffer.Advance();
                """)
                .Replace("""
                        while (true)
                        {
                """, """
                        while (true)
                        {
                            feedVersionRollbackRequired = true;
                """);
            var clearDropped = source.Replace("""
                            /* A comment between the write and the clear. */
                            feedVersionRollbackRequired = false;
                """, "");
            var clearInsideAnIf = source.Replace("""
                            /* A comment between the write and the clear. */
                            feedVersionRollbackRequired = false;
                """, """
                            if (done) { feedVersionRollbackRequired = false; }
                """);
            var clearBetweenTheFetchAndTheWrite = source.Replace("""
                            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
                """, """
                            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
                            feedVersionRollbackRequired = false;
                """);
            Assert.All(new[] { setDropped, setBeforeTheRollbackBlock, clearDropped, clearInsideAnIf, clearBetweenTheFetchAndTheWrite }, mutant => Assert.NotEqual(source, mutant));
            Assert.Single(FindProblems("Sample.cs", clearBetweenTheFetchAndTheWrite));
            Assert.Single(FindProblems("Sample.cs", setDropped));
            Assert.Single(FindProblems("Sample.cs", setBeforeTheRollbackBlock));
            Assert.Single(FindProblems("Sample.cs", clearDropped));
            Assert.Single(FindProblems("Sample.cs", clearInsideAnIf));
        }

        /// <summary>
        /// The scan on a write whose duplicate key failure is recovered by a second write in a catch: it accepts the clear
        /// immediately after the try statement, and rejects the clear before the write, between the write and the recovery,
        /// only in the catch, or missing, the set after the fetch, and a catch that is not a write's recovery.
        /// </summary>
        [Fact]
        public void TheScan_AcceptsTheClearAfterAWriteAndItsRecovery_AndRejectsAMissingOrMisplacedClear()
        {
            const string source = """
                class SampleProcessor2
                {
                    bool feedVersionRollbackRequired = false;

                    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
                    {
                        while (true)
                        {
                            if (feedVersionRollbackRequired == true)
                            {
                                feeder.Rollback(saved);
                                feedVersionRollbackRequired = false;
                            }
                            feedVersionRollbackRequired = true;
                            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
                            Func<Context, CancellationToken, Task> persistAsync = async (pollyContext, _) =>
                            {
                                try { await WriteAsync(); }
                                catch (Exception ex) { feedVersionRollbackRequired = true; throw; }
                            };
                            try
                            {
                                await somePolicy.ExecuteAsync(persistAsync, new Context(), stopToken);
                            }
                            catch (Exception exception) when (IsDuplicate(exception))
                            {
                                skip = true;
                                await somePolicy.ExecuteAsync(persistAsync, new Context(), stopToken);
                                LogSkipped();
                            }

                            // The batch is committed.
                            feedVersionRollbackRequired = false;
                            feeder.FeedResultData.Clear();
                        }
                    }
                }
                """;
            const string clearAfterTheTry = """
                            // The batch is committed.
                            feedVersionRollbackRequired = false;
                """;

            Assert.Empty(FindProblems("Sample.cs", source));

            var clearBeforeTheWrite = source.Replace("""
                            try
                            {
                                await somePolicy
                """, """
                            try
                            {
                                feedVersionRollbackRequired = false;
                                await somePolicy
                """);
            var clearBetweenTheWriteAndTheRecovery = source.Replace("""
                                skip = true;
                """, """
                                skip = true;
                                feedVersionRollbackRequired = false;
                """);
            var clearOnlyInTheCatch = source.Replace(clearAfterTheTry, "").Replace("""
                                LogSkipped();
                """, """
                                LogSkipped();
                                feedVersionRollbackRequired = false;
                """);
            var clearDropped = source.Replace(clearAfterTheTry, "");
            var setAfterTheFetch = source.Replace("""
                            feedVersionRollbackRequired = true;
                            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
                """, """
                            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
                            feedVersionRollbackRequired = true;
                """);
            var catchNotFiltered = source.Replace(" when (IsDuplicate(exception))", "");
            var tryNotEndingWithTheWrite = source.Replace("""
                                await somePolicy.ExecuteAsync(persistAsync, new Context(), stopToken);
                            }
                            catch
                """, """
                                await somePolicy.ExecuteAsync(persistAsync, new Context(), stopToken);
                                Log();
                            }
                            catch
                """);
            var clearMovedBeforeTheWrite = clearBeforeTheWrite.Replace(clearAfterTheTry, "");
            var mutants = new[] { clearBeforeTheWrite, clearMovedBeforeTheWrite, clearBetweenTheWriteAndTheRecovery, clearOnlyInTheCatch, clearDropped, setAfterTheFetch, catchNotFiltered, tryNotEndingWithTheWrite };
            Assert.All(mutants, mutant => Assert.NotEqual(source, mutant));
            Assert.NotEqual(clearBeforeTheWrite, clearMovedBeforeTheWrite);
            Assert.Single(FindProblems("Sample.cs", clearBeforeTheWrite));
            Assert.Equal(2, FindProblems("Sample.cs", clearMovedBeforeTheWrite).Count);
            Assert.Single(FindProblems("Sample.cs", clearBetweenTheWriteAndTheRecovery));
            Assert.Single(FindProblems("Sample.cs", clearDropped));
            Assert.Single(FindProblems("Sample.cs", setAfterTheFetch));
            Assert.NotEmpty(FindProblems("Sample.cs", clearOnlyInTheCatch));
            Assert.NotEmpty(FindProblems("Sample.cs", catchNotFiltered));
            Assert.NotEmpty(FindProblems("Sample.cs", tryNotEndingWithTheWrite));
        }

        /// <summary>
        /// The ways the loop of the processor in <paramref name="file"/> breaks the rule, if any, each with its line.
        /// </summary>
        static List<string> FindProblems(string file, string source)
        {
            var code = BlankCommentsAndLiterals(source);
            var problems = new List<string>();
            string Problem(int index, string text) => $"{file}:{code.Take(index).Count(character => character == '\n') + 1}: {text}";

            var declaration = ExecuteAsyncDeclaration.Match(code);
            if (!declaration.Success)
            {
                problems.Add($"{file}: no ExecuteAsync method found.");
                return problems;
            }
            var bodyOpen = code.IndexOf('{', MatchingClose(code, declaration.Index + declaration.Length - 1));
            var bodyClose = MatchingClose(code, bodyOpen);
            bool InBody(Match match) => match.Index > bodyOpen && match.Index < bodyClose;

            // The set: the statement immediately before the fetch, after the block that acts on the flag.
            var setPosition = -1;
            var fetches = FetchCall.Matches(code).Where(InBody).ToList();
            var rollbackBlocks = RollbackBlockHeader.Matches(code).Where(InBody).ToList();
            if (fetches.Count != 1 || rollbackBlocks.Count != 1)
            {
                problems.Add(Problem(bodyOpen, $"ExecuteAsync holds {fetches.Count} fetches and {rollbackBlocks.Count} blocks that act on the flag, not one of each."));
            }
            else
            {
                var rollbackBlockOpen = rollbackBlocks[0].Index + rollbackBlocks[0].Length - 1;
                var rollbackBlockClose = MatchingClose(code, rollbackBlockOpen);
                if (!Statements(code, rollbackBlockOpen + 1, rollbackBlockClose).Contains(Normalize(ClearFlag)))
                {
                    problems.Add(Problem(rollbackBlockOpen, $"the block that acts on the flag doesn't clear it ({ClearFlag})."));
                }
                var setEnd = PreviousBoundary(code, fetches[0].Index);
                var set = code[setEnd] == ';' ? Normalize(code[(PreviousBoundary(code, setEnd) + 1)..(setEnd + 1)]) : null;
                if (set != Normalize(SetFlag))
                {
                    problems.Add(Problem(fetches[0].Index, $"the statement immediately before the fetch is not {SetFlag}"));
                }
                else if (setEnd < rollbackBlockClose)
                {
                    problems.Add(Problem(setEnd, $"{SetFlag} comes before the end of the block that acts on the flag, which clears it again."));
                }
                else
                {
                    setPosition = setEnd;
                }
            }

            // The clear: the statement immediately after the last policy call of the loop. When that call is in a catch, it
            // must be a write's recovery: the try block ends with the write's own policy call, the catch is the try's only
            // clause and is filtered, and the clear is the statement immediately after the whole try statement.
            var lastPolicyCall = PolicyExecuteCall.Matches(code).Where(InBody).LastOrDefault();
            if (lastPolicyCall == null)
            {
                problems.Add(Problem(bodyOpen, "ExecuteAsync holds no policy call."));
                return problems;
            }
            var callClose = MatchingClose(code, lastPolicyCall.Index + lastPolicyCall.Length - 1);
            var callEnd = SkipWhitespace(code, callClose + 1);
            var statementEnd = callEnd < code.Length && code[callEnd] == ';' ? callEnd : -1;
            var enclosingOpen = EnclosingBlockOpen(code, lastPolicyCall.Index);
            if (statementEnd >= 0 && enclosingOpen >= 0 && CatchHeader.IsMatch(code[(PreviousBoundary(code, enclosingOpen) + 1)..enclosingOpen]))
            {
                var recoveryCatchClose = WriteAndRecoveryCatchClose(code, enclosingOpen);
                if (recoveryCatchClose < 0)
                {
                    problems.Add(Problem(lastPolicyCall.Index, "the last policy call of ExecuteAsync is in a catch that is not a write's recovery: a try block that ends with the write's policy call, then one catch, filtered with when, and no finally."));
                }
                else if (Statements(code, statementEnd + 1, recoveryCatchClose).Contains(Normalize(ClearFlag)))
                {
                    problems.Add(Problem(lastPolicyCall.Index, $"{ClearFlag} is in the recovery's catch: the batch would still count as unsaved after a write that didn't fail."));
                }
                statementEnd = recoveryCatchClose;
            }
            var clearEnd = statementEnd >= 0 ? NextBoundary(code, statementEnd + 1) : -1;
            var clear = clearEnd >= 0 && code[clearEnd] == ';' ? Normalize(code[(statementEnd + 1)..(clearEnd + 1)]) : null;
            if (clear != Normalize(ClearFlag))
            {
                problems.Add(Problem(lastPolicyCall.Index, $"the statement immediately after the last policy call of ExecuteAsync (or after the try statement of the write and its recovery) is not {ClearFlag}"));
            }

            // Nothing clears the flag between the set and that clear: a clear there would undo the set before the batch is written.
            if (setPosition >= 0 && setPosition < callEnd && Statements(code, setPosition + 1, callEnd).Contains(Normalize(ClearFlag)))
            {
                problems.Add(Problem(setPosition, $"{ClearFlag} appears between the set and the end of the last policy call: the batch would no longer count as unsaved."));
            }
            return problems;
        }

        /// <summary>
        /// The statements directly in the code between <paramref name="start"/> and <paramref name="end"/>, normalised.
        /// </summary>
        static List<string> Statements(string code, int start, int end)
        {
            var statements = new List<string>();
            var statementStart = start;
            for (var index = start; index < end; index++)
            {
                if (code[index] is ';' or '{' or '}')
                {
                    statements.Add(Normalize(code[statementStart..(index + 1)]));
                    statementStart = index + 1;
                }
            }
            return statements;
        }

        /// <summary>
        /// A statement with all whitespace removed, so that its layout doesn't matter.
        /// </summary>
        static string Normalize(string statement) => Regex.Replace(statement, @"\s+", "");

        /// <summary>
        /// The position of the last ';', '{' or '}' before <paramref name="index"/>: the end of the statement or block before.
        /// </summary>
        static int PreviousBoundary(string code, int index)
        {
            var position = index - 1;
            while (position >= 0 && code[position] is not (';' or '{' or '}'))
            {
                position--;
            }
            return position;
        }

        /// <summary>
        /// The position of the first ';', '{' or '}' at or after <paramref name="index"/>, or -1.
        /// </summary>
        static int NextBoundary(string code, int index)
        {
            for (var position = index; position < code.Length; position++)
            {
                if (code[position] is ';' or '{' or '}')
                {
                    return position;
                }
            }
            return -1;
        }

        /// <summary>
        /// The position of the first character at or after <paramref name="index"/> that is not whitespace.
        /// </summary>
        static int SkipWhitespace(string code, int index)
        {
            while (index < code.Length && char.IsWhiteSpace(code[index]))
            {
                index++;
            }
            return index;
        }

        /// <summary>
        /// The position of the '{' of the innermost block that holds <paramref name="index"/>, or -1.
        /// </summary>
        static int EnclosingBlockOpen(string code, int index)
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
                    case '(':
                    case '[':
                    case '{':
                        if (depth > 0)
                        {
                            depth--;
                        }
                        else if (code[position] == '{')
                        {
                            return position;
                        }
                        break;
                }
            }
            return -1;
        }

        /// <summary>
        /// For the catch block that opens at <paramref name="catchOpen"/>: the position of its closing brace when it is the
        /// only clause, filtered with when, of a try statement whose try block ends with a policy call (a write, and the
        /// catch that recovers it), with no finally; otherwise -1.
        /// </summary>
        static int WriteAndRecoveryCatchClose(string code, int catchOpen)
        {
            var catchClose = MatchingClose(code, catchOpen);
            var tryClose = PreviousBoundary(code, catchOpen);
            if (!FilteredCatchHeader.IsMatch(code[(tryClose + 1)..catchOpen]) || tryClose < 0 || code[tryClose] != '}')
            {
                return -1;
            }
            var tryOpen = MatchingOpen(code, tryClose);
            if (!TryHeader.IsMatch(code[(PreviousBoundary(code, tryOpen) + 1)..tryOpen]))
            {
                return -1;
            }
            var write = PolicyExecuteCall.Matches(code).LastOrDefault(match => match.Index > tryOpen && match.Index < tryClose);
            if (write == null)
            {
                return -1;
            }
            var writeEnd = SkipWhitespace(code, MatchingClose(code, write.Index + write.Length - 1) + 1);
            if (writeEnd >= code.Length || code[writeEnd] != ';' || SkipWhitespace(code, writeEnd + 1) != tryClose)
            {
                return -1;
            }
            return Regex.IsMatch(code[SkipWhitespace(code, catchClose + 1)..], @"^(catch|finally)\b") ? -1 : catchClose;
        }

        /// <summary>
        /// The position of the parenthesis, bracket or brace that opens the one that closes at <paramref name="close"/>.
        /// </summary>
        static int MatchingOpen(string code, int close)
        {
            var depth = 0;
            for (var index = close; index >= 0; index--)
            {
                switch (code[index])
                {
                    case ')':
                    case ']':
                    case '}':
                        depth++;
                        break;
                    case '(':
                    case '[':
                    case '{':
                        if (--depth == 0)
                        {
                            return index;
                        }
                        break;
                }
            }
            throw new InvalidOperationException($"The bracket at position {close} is not opened.");
        }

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
                if (File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.sln")) && Directory.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter")))
                {
                    return directory.FullName;
                }
            }
            throw new InvalidOperationException($"No folder above '{AppContext.BaseDirectory}' holds MyGeotabAPIAdapter.sln and the MyGeotabAPIAdapter project.");
        }

        /// <summary>
        /// Returns <paramref name="source"/> with its comments, strings and character literals replaced by spaces, keeping
        /// every position and line break. Interpolated strings are blanked whole, holes included: no statement this guard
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
