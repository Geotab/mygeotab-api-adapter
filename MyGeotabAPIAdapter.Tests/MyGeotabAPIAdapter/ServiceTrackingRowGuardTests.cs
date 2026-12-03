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
    /// Guards the MyGeotab API Adapter's services against checking another service's tracking row at start-up. Each service
    /// checks, before it starts, that no other copy of the adapter runs it against the same database (the machine name in
    /// its tracking row) and that no newer copy has run it (the version), and then writes this machine's name and this
    /// version to its tracking row. The check must read the row the service writes: a row that nothing writes holds neither,
    /// and a check of it passes whatever the service's own row holds. So every service whose start-up calls
    /// <c>ValidateAdapterEnvironment</c> must pass it the <see cref="AdapterService"/> value named after the service itself,
    /// in one call, and its start-up tracking write (the one that writes the adapter's version and machine name) must name
    /// the same value.
    /// </summary>
    public class ServiceTrackingRowGuardTests
    {
        // How many services check their environment at start-up. Pinned, so that a service the scan stops recognising fails the
        // test instead of going unchecked: when you add or remove one, check that it follows the rule above and update this.
        const int ExpectedValidatingServiceCount = 29;

        // The start-up check.
        static readonly Regex ValidateCall = new(@"\bValidateAdapterEnvironment\s*\(", RegexOptions.Compiled);

        // A tracking write; the start-up one is the one whose arguments include the adapter's version and machine name.
        static readonly Regex TrackingWriteCall = new(@"\bUpdateDbOServiceTrackingRecordAsync\s*\(", RegexOptions.Compiled);

        const string VersionArgumentStart = "adapterEnvironment.AdapterVersion";
        const string MachineNameArgument = "adapterEnvironment.AdapterMachineName";

        [Fact]
        public void EveryServiceThatChecksItsEnvironment_ChecksAndWritesItsOwnTrackingRow()
        {
            var servicesDirectory = Path.Combine(FindRepositoryRoot(), "MyGeotabAPIAdapter", "Services");
            var services = Directory.EnumerateFiles(servicesDirectory, "*.cs")
                .Select(file => (File: Path.GetFileName(file), Source: File.ReadAllText(file)))
                .Where(service => ValidateCall.IsMatch(BlankCommentsAndLiterals(service.Source)))
                .ToList();

            var problems = services.SelectMany(service => FindProblems(service.File, service.Source)).ToList();

            // The problems first, so that a service that breaks the rule is named rather than only counted.
            Assert.True(problems.Count == 0, "A service must pass the AdapterService value named after itself (AdapterService.<its file name>) as the service argument of its one ValidateAdapterEnvironment call, and name the same value in its start-up tracking write (the one that writes adapterEnvironment.AdapterVersion and adapterEnvironment.AdapterMachineName). Otherwise its start-up check reads a row it doesn't write:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
            Assert.True(services.Count == ExpectedValidatingServiceCount, $"The scan found {services.Count} services that call ValidateAdapterEnvironment, not {ExpectedValidatingServiceCount}: {string.Join(", ", services.Select(service => service.File))}. If one was added or removed, check that it follows the rule and update {nameof(ExpectedValidatingServiceCount)}.");
        }

        /// <summary>
        /// The scan itself, on a sample: it accepts a service that checks and writes its own row, with the check's arguments
        /// over two lines and with decoys in a comment and a string, and ignores a tracking write that is not the start-up
        /// one. It rejects another service's value in the check, another service's value in the start-up tracking write, a
        /// check with no service argument, and a second check.
        /// </summary>
        [Fact]
        public void TheScan_AcceptsAServiceThatChecksAndWritesItsOwnRow_AndRejectsAnotherRowOrAMissingArgument()
        {
            const string source = """
                class SampleService2
                {
                    public override async Task StartAsync(CancellationToken cancellationToken)
                    {
                        var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
                        // adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.SampleService, false);
                        adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings,
                            AdapterService.SampleService2, adapterConfiguration.DisableMachineNameValidation);
                        logger.Info("ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.SampleService, false)");
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.SampleService, DateTime.UtcNow, feeder.LastFeedVersion);
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.SampleService2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
                    }
                }
                """;

            Assert.Empty(FindProblems("SampleService2.cs", source));

            var anotherRowChecked = source.Replace("AdapterService.SampleService2, adapterConfiguration", "AdapterService.SampleService, adapterConfiguration");
            var anotherRowWritten = source.Replace("AdapterService.SampleService2, adapterEnvironment.AdapterVersion", "AdapterService.SampleService, adapterEnvironment.AdapterVersion");
            var serviceArgumentMissing = source.Replace("AdapterService.SampleService2, adapterConfiguration", "adapterConfiguration");
            var secondCheck = source.Replace("""
                        logger.Info(
                """, """
                        adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.SampleService2, false);
                        logger.Info(
                """);
            var mutants = new[] { anotherRowChecked, anotherRowWritten, serviceArgumentMissing, secondCheck };
            Assert.All(mutants, mutant => Assert.NotEqual(source, mutant));
            Assert.Contains("passes AdapterService.SampleService as the service", Assert.Single(FindProblems("SampleService2.cs", anotherRowChecked)));
            Assert.Contains("start-up tracking write", Assert.Single(FindProblems("SampleService2.cs", anotherRowWritten)));
            Assert.Single(FindProblems("SampleService2.cs", serviceArgumentMissing));
            Assert.Single(FindProblems("SampleService2.cs", secondCheck));
        }

        /// <summary>
        /// The ways the service in <paramref name="file"/> breaks the rule, if any, each with its line.
        /// </summary>
        static List<string> FindProblems(string file, string source)
        {
            var code = BlankCommentsAndLiterals(source);
            var problems = new List<string>();
            var expected = $"AdapterService.{Path.GetFileNameWithoutExtension(file)}";
            string Problem(int index, string text) => $"{file}:{code.Take(index).Count(character => character == '\n') + 1}: {text}";

            var checks = ValidateCall.Matches(code).ToList();
            if (checks.Count != 1)
            {
                problems.Add($"{file}: it calls ValidateAdapterEnvironment {checks.Count} times, not once.");
            }
            else
            {
                var arguments = Arguments(code, checks[0]);
                var serviceArgument = arguments.Count >= 3 ? arguments[1] : null;
                if (serviceArgument != expected)
                {
                    problems.Add(Problem(checks[0].Index, $"its ValidateAdapterEnvironment call passes {(arguments.Count >= 3 ? arguments[1] : $"no service argument ({arguments.Count} arguments)")} as the service, not {expected}."));
                }
            }

            var startUpWrites = TrackingWriteCall.Matches(code)
                .Select(match => (Match: match, Arguments: Arguments(code, match)))
                .Where(write => write.Arguments.Any(argument => argument.StartsWith(VersionArgumentStart, StringComparison.Ordinal)) && write.Arguments.Contains(MachineNameArgument))
                .ToList();
            if (startUpWrites.Count != 1)
            {
                problems.Add($"{file}: it holds {startUpWrites.Count} start-up tracking writes (UpdateDbOServiceTrackingRecordAsync with {VersionArgumentStart}... and {MachineNameArgument}), not one.");
            }
            else if (startUpWrites[0].Arguments.Count < 2 || startUpWrites[0].Arguments[1] != expected)
            {
                problems.Add(Problem(startUpWrites[0].Match.Index, $"its start-up tracking write names {(startUpWrites[0].Arguments.Count >= 2 ? startUpWrites[0].Arguments[1] : "no service")}, not {expected}."));
            }
            return problems;
        }

        /// <summary>
        /// The arguments of the call whose name and opening parenthesis <paramref name="call"/> matched, split at its top-level
        /// commas and normalised.
        /// </summary>
        static List<string> Arguments(string code, Match call)
        {
            var open = call.Index + call.Length - 1;
            var close = MatchingClose(code, open);
            var arguments = new List<string>();
            var depth = 0;
            var argumentStart = open + 1;
            for (var index = open + 1; index < close; index++)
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
                    case ',' when depth == 0:
                        arguments.Add(Normalize(code[argumentStart..index]));
                        argumentStart = index + 1;
                        break;
                }
            }
            var last = Normalize(code[argumentStart..close]);
            if (last.Length != 0 || arguments.Count != 0)
            {
                arguments.Add(last);
            }
            return arguments;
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
                if (File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.sln")) && Directory.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter")))
                {
                    return directory.FullName;
                }
            }
            throw new InvalidOperationException($"No folder above '{AppContext.BaseDirectory}' holds MyGeotabAPIAdapter.sln and the MyGeotabAPIAdapter project.");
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
