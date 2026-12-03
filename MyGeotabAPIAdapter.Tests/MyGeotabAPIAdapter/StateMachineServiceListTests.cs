using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The list of services in Program.cs that register with the state machine. The state machine used to track the
    /// maintenance pause of the services on that list only, so a service that registered but was left off it wasn't
    /// waited for, at the first Level 2 or periodic partition run after each start, until it had paused once. Four
    /// services had been left off it. The state machine now tracks any service that registers, and the list is checked
    /// against the adapter's hosted services. The first test can't tell whether a listed service actually calls
    /// <see cref="IStateMachine2{T}.RegisterService"/>; the services' own tests cover that.
    /// </summary>
    public class StateMachineServiceListTests
    {
        // The adapter's hosted services that don't register with the state machine, each for its own reason. A new hosted
        // service fails the first test until it is either listed in Program.cs or added here.
        static readonly IReadOnlyDictionary<string, string> ServicesThatDontRegister = new Dictionary<string, string>
        {
            [nameof(DatabaseMaintenanceService2)] = "it is the service that pauses the others",
            [nameof(GcapWriterHeartbeatService)] = "it must keep the Cloud Analytics Publisher's writer heartbeat going through the pause, and writes only gcap rows, which neither Level 2 (its views list dbo or public only) nor the partition run touch",
        };

        /// <summary>
        /// Every hosted service in the adapter's assembly that registers with the state machine is on Program.cs's list,
        /// and the list names nothing else.
        /// </summary>
        [Fact]
        public void EveryServiceThatRegistersWithTheStateMachine_IsListedInProgram()
        {
            var services = typeof(Program).Assembly.GetTypes()
                .Where(type => type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters && typeof(IHostedService).IsAssignableFrom(type))
                .Select(type => type.Name)
                .ToList();
            Assert.Superset(ServicesThatDontRegister.Keys.ToHashSet(), services.ToHashSet());

            var expected = services.Where(name => !ServicesThatDontRegister.ContainsKey(name)).OrderBy(name => name, StringComparer.Ordinal).ToList();
            var listed = Program.StateMachineServiceNames.OrderBy(name => name, StringComparer.Ordinal).ToList();

            Assert.Equal(expected, listed);
        }

        /// <summary>
        /// A service that registers to take part in the pause without being on the list is still waited for at the first
        /// pause, rather than only from its second.
        /// </summary>
        [Fact]
        public void AServiceThatRegistersWithoutBeingListed_IsWaitedForAtTheFirstPause()
        {
            var stateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), new List<ServiceOptions>());

            stateMachine.RegisterService("UnlistedService", true);

            Assert.Contains("UnlistedService", stateMachine.GetServicesNotYetPausedForDbMaintenance().Split(", ", StringSplitOptions.RemoveEmptyEntries));
        }
    }
}
