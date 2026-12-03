using Geotab.Checkmate.ObjectModel.Engine;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// A <see cref="Geotab.Checkmate.ObjectModel.Engine.FaultData"/> record whose diagnostic is not yet in the adapter database, held by FaultDataProcessor2 with the device and dismiss-user Ids it resolved when the record arrived, which mapping the record needs once its diagnostic arrives.
    /// </summary>
    /// <param name="FaultData">The record, after the device and diagnostic filters and the hydration of its child objects.</param>
    /// <param name="DeviceId">The adapter database Id of the record's device.</param>
    /// <param name="DismissUserId">The adapter database Id of the user who dismissed the fault, if any.</param>
    internal sealed record DeferredFaultData(FaultData FaultData, long DeviceId, long? DismissUserId);
}
