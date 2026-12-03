using NLog;
using NLog.Config;
using NLog.Targets;
using System;
using System.Collections.Generic;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Captures what the classes given log through their own loggers, at Info and above (or from the level given), until
    /// disposed. Test classes run in parallel, so captures change the one shared NLog configuration only under a lock, and
    /// apply a change with <see cref="LogManager.ReconfigExistingLoggers()"/>: assigning <see cref="LogManager.Configuration"/>
    /// again would close and reopen every target, dropping what other tests log meanwhile.
    /// </summary>
    sealed class LogLineCapture : IDisposable
    {
        static readonly object ConfigurationLock = new();

        readonly LoggingConfiguration configuration;
        readonly List<LoggingRule> rules = [];
        readonly MemoryTarget target;

        public LogLineCapture(params Type[] sources)
            : this(LogLevel.Info, sources)
        {
        }

        /// <summary>
        /// Captures from <paramref name="minimumLevel"/> up, as a test of what is logged at Debug needs; the capture also turns
        /// that level on for the classes given while it lasts.
        /// </summary>
        public LogLineCapture(LogLevel minimumLevel, params Type[] sources)
        {
            target = new MemoryTarget($"{nameof(LogLineCapture)}{Guid.NewGuid():N}") { Layout = "${level:uppercase=true}|${message}" };
            lock (ConfigurationLock)
            {
                var current = LogManager.Configuration;
                configuration = current ?? new LoggingConfiguration();
                configuration.AddTarget(target);
                foreach (var source in sources)
                {
                    var rule = new LoggingRule(source.FullName, minimumLevel, LogLevel.Fatal, target);
                    rules.Add(rule);
                    // First, so that no final rule in the existing configuration can stop it from seeing a line.
                    configuration.LoggingRules.Insert(0, rule);
                }
                if (current is null)
                {
                    LogManager.Configuration = configuration;
                }
                else
                {
                    LogManager.ReconfigExistingLoggers();
                }
            }
        }

        /// <summary>The lines logged so far, each as LEVEL|message.</summary>
        public IReadOnlyList<string> Lines
        {
            get
            {
                // Enumerated, not copied: another test logging through the same class can add a line between a copy's count and
                // its copy.
                var lines = new List<string>();
                foreach (var line in target.Logs)
                {
                    lines.Add(line);
                }
                return lines;
            }
        }

        /// <summary>
        /// A copy of the shared NLog configuration's rules, taken under the lock that captures change them under: enumerating
        /// the live list while another test class's capture adds or removes a rule throws.
        /// </summary>
        public static IReadOnlyList<LoggingRule> CurrentRules()
        {
            lock (ConfigurationLock)
            {
                return LogManager.Configuration is { } current ? [.. current.LoggingRules] : [];
            }
        }

        public void Dispose()
        {
            lock (ConfigurationLock)
            {
                foreach (var rule in rules)
                {
                    configuration.LoggingRules.Remove(rule);
                }
                LogManager.ReconfigExistingLoggers();
                configuration.RemoveTarget(target.Name);
            }
        }
    }
}
