using System;
using System.Collections.Generic;
using System.Threading;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A stand-in for the adapter's stop signals (<see cref="IAdapterStopTokens"/>) whose <see cref="Stopping"/> token a
    /// test cancels with <see cref="SignalStop"/> and can then swap for a live one with <see cref="SwapInLiveStoppingToken"/>,
    /// to show that a stop leaves nothing behind that blocks later work. <see cref="Grace"/> is never cancelled.
    /// </summary>
    public sealed class SwappableAdapterStopTokens : IAdapterStopTokens, IDisposable
    {
        readonly object sync = new();
        readonly List<CancellationTokenSource> stoppingTokenSources = new() { new CancellationTokenSource() };
        readonly CancellationTokenSource graceTokenSource = new();

        /// <summary>
        /// Creates a <see cref="SwappableAdapterStopTokens"/> whose <see cref="Stopping"/> token is already cancelled.
        /// </summary>
        public static SwappableAdapterStopTokens CreateStopped()
        {
            var adapterStopTokens = new SwappableAdapterStopTokens();
            adapterStopTokens.SignalStop();
            return adapterStopTokens;
        }

        /// <inheritdoc/>
        public CancellationToken Stopping
        {
            get
            {
                lock (sync)
                {
                    return stoppingTokenSources[^1].Token;
                }
            }
        }

        /// <inheritdoc/>
        public CancellationToken Grace => graceTokenSource.Token;

        /// <summary>
        /// Cancels the current <see cref="Stopping"/> token.
        /// </summary>
        public void SignalStop()
        {
            CancellationTokenSource current;
            lock (sync)
            {
                current = stoppingTokenSources[^1];
            }
            current.Cancel();
        }

        /// <summary>
        /// Replaces the <see cref="Stopping"/> token with one that is not cancelled. Tokens handed out before stay as they
        /// were.
        /// </summary>
        public void SwapInLiveStoppingToken()
        {
            lock (sync)
            {
                stoppingTokenSources.Add(new CancellationTokenSource());
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (sync)
            {
                foreach (var stoppingTokenSource in stoppingTokenSources)
                {
                    stoppingTokenSource.Dispose();
                }
            }
            graceTokenSource.Dispose();
        }
    }
}
