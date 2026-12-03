using NLog;
using NLog.Config;
using NLog.Targets;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Captures, until disposed, the warnings and errors that the named loggers log from the code the creating test runs,
    /// as "level|message". The events are told apart from those of tests running at the same time by a scope property that
    /// flows with the creating test's asynchronous calls. It changes NLog's global configuration, so the tests that use it
    /// belong to <see cref="DIGOrchestratorStopTestCollection"/>, whose tests run one at a time.
    /// </summary>
    sealed class DIGStopLogCapture : IDisposable
    {
        const string ScopePropertyName = nameof(DIGStopLogCapture);

        readonly LoggingConfiguration configuration;
        readonly List<LoggingRule> rules = new();
        readonly MemoryTarget target;
        readonly IDisposable scope;
        readonly string captureId = Guid.NewGuid().ToString("N");

        /// <summary>
        /// Starts capturing.
        /// </summary>
        /// <param name="loggerNamePatterns">The names of the loggers to capture, which may end with '*'.</param>
        public DIGStopLogCapture(params string[] loggerNamePatterns)
        {
            target = new MemoryTarget($"{nameof(DIGStopLogCapture)}{captureId}") { Layout = $"${{scopeproperty:item={ScopePropertyName}}}|${{level}}|${{message}}" };
            configuration = LogManager.Configuration ?? new LoggingConfiguration();
            configuration.AddTarget(target);
            foreach (var loggerNamePattern in loggerNamePatterns)
            {
                var rule = new LoggingRule(loggerNamePattern, NLog.LogLevel.Warn, NLog.LogLevel.Fatal, target);
                // Inserted first, so that no final rule in the existing configuration can stop it from seeing an event.
                configuration.LoggingRules.Insert(0, rule);
                rules.Add(rule);
            }
            LogManager.Configuration = configuration;
            scope = ScopeContext.PushProperty(ScopePropertyName, captureId);
        }

        /// <summary>
        /// The events captured so far, as "level|message".
        /// </summary>
        public IList<string> Events => target.Logs
            .Where(logEvent => logEvent.StartsWith(captureId + "|", StringComparison.Ordinal))
            .Select(logEvent => logEvent[(captureId.Length + 1)..])
            .ToList();

        public void Dispose()
        {
            scope.Dispose();
            foreach (var rule in rules)
            {
                configuration.LoggingRules.Remove(rule);
            }
            configuration.RemoveTarget(target.Name);
            LogManager.Configuration = configuration;
        }
    }
}
