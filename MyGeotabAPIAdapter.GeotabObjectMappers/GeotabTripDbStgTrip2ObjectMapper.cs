using Geotab.Checkmate.ObjectModel;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Models;

namespace MyGeotabAPIAdapter.GeotabObjectMappers
{
    /// <summary>
    /// A class with methods involving mapping between <see cref="Trip"/> and <see cref="DbStgTrip2"/> entities.
    /// </summary>
    public class GeotabTripDbStgTrip2ObjectMapper : IGeotabTripDbStgTrip2ObjectMapper
    {
        public GeotabTripDbStgTrip2ObjectMapper()
        {
        }

        /// <inheritdoc/>
        public DbStgTrip2 CreateEntity(Trip entityToMapTo, long deviceId, long? driverId)
        {
            DbStgTrip2 dbStgTrip2 = new()
            {
                DatabaseWriteOperationType = Database.Common.DatabaseWriteOperationType.Insert,
                AfterHoursDistance = entityToMapTo.AfterHoursDistance,
                AfterHoursDrivingDuration = entityToMapTo.AfterHoursDrivingDuration,
                AfterHoursEnd = entityToMapTo.AfterHoursEnd,
                AfterHoursStart = entityToMapTo.AfterHoursStart,
                AfterHoursStopDuration = entityToMapTo.AfterHoursStopDuration,
                AverageSpeed = entityToMapTo.AverageSpeed,
                DeletedDateTime = entityToMapTo.DeletedDateTime,
                DeviceId = deviceId,
                Distance = entityToMapTo.Distance,
                DriverId = driverId,
                DrivingDuration = entityToMapTo.DrivingDuration,
                EngineHours = entityToMapTo.EngineHours,
                EntityStatus = (int)Common.DatabaseRecordStatus.Active, // Always Active in staging. spMerge_stg_Trips2 doesn't copy it: it sets Trips2.EntityStatus from DeletedDateTime (mapped above), Deleted when the trip was deleted on the MYG side and Active otherwise.
                GeotabId = entityToMapTo.Id.ToString(),
                IdlingDuration = entityToMapTo.IdlingDuration,
                MaximumSpeed = entityToMapTo.MaximumSpeed,
                NextTripStart = entityToMapTo.NextTripStart,
                Odometer = entityToMapTo.Odometer,
                SpeedRange1 = entityToMapTo.SpeedRange1,
                SpeedRange1Duration = entityToMapTo.SpeedRange1Duration,
                SpeedRange2 = entityToMapTo.SpeedRange2,
                SpeedRange2Duration = entityToMapTo.SpeedRange2Duration,
                SpeedRange3 = entityToMapTo.SpeedRange3,
                SpeedRange3Duration = entityToMapTo.SpeedRange3Duration,
                Start = entityToMapTo.Start,
                Stop = entityToMapTo.Stop,
                StopDuration = entityToMapTo.StopDuration,
                WorkDistance = entityToMapTo.WorkDistance,
                WorkDrivingDuration = entityToMapTo.WorkDrivingDuration,
                WorkStopDuration = entityToMapTo.WorkStopDuration,
                RecordLastChangedUtc = DateTime.UtcNow
            };
            if (entityToMapTo.StopPoint != null)
            {
                dbStgTrip2.StopPointX = entityToMapTo.StopPoint.X;
                dbStgTrip2.StopPointY = entityToMapTo.StopPoint.Y;
            }
            return dbStgTrip2;
        }
    }
}
