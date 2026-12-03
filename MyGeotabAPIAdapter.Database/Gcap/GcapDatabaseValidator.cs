using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// A class that validates the Cloud Analytics Publisher's schema, gcap, in the adapter database, to make sure that its
    /// version matches the one this release requires. The publisher calls it at every start, and the adapter whenever
    /// publishing is switched on.
    /// </summary>
    public class GcapDatabaseValidator : IGcapDatabaseValidator
    {
        // The required version of the gcap schema for the current release. Any time the gcap schema changes as part of a
        // release:
        // 1. This value should be updated to reflect the release version at the time.
        // 2. The changes should be included in a single script file per database provider, in the Cloud Analytics
        //    Publisher's Scripts folder, named "prefix_version_suffix.sql" (e.g. "PG_5.4.0.0_Upgrade.sql"), where the
        //    version portion of the filename is equal to the value of this constant.
        internal const string RequiredGcapDatabaseVersion = "5.3.0.0";

        static readonly string versionTableName = $"{GcapDatabaseObjectNames.SchemaName}.{GcapDatabaseObjectNames.MiddlewareVersionInfoTableName}";

        readonly IExceptionHelper exceptionHelper;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context;

        /// <summary>
        /// Initializes a new instance of the <see cref="GcapDatabaseValidator"/> class.
        /// </summary>
        public GcapDatabaseValidator(IExceptionHelper exceptionHelper, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
        {
            this.exceptionHelper = exceptionHelper;
            this.context = context;
        }

        /// <inheritdoc/>
        public void ValidateDatabaseVersion()
        {
            try
            {
                string applicationName = Assembly.GetEntryAssembly()?.GetName().Name;
                string applicationVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString();

                IEnumerable<DbGcapMiddlewareVersionInfo> dbGcapMiddlewareVersionInfos;
                using (var cancellationTokenSource = new CancellationTokenSource())
                {
                    try
                    {
                        var dbGcapMiddlewareVersionInfoRepo = new BaseRepository<DbGcapMiddlewareVersionInfo>(context);
                        // The adapter calls this from its start-up check, as the host starts, before any hosted service is
                        // created; the publisher calls it from its hosted service's start-up steps. Neither has a
                        // synchronization context to deadlock on.
#pragma warning disable VSTHRD002 // Avoid problematic synchronous waits
                        dbGcapMiddlewareVersionInfos = dbGcapMiddlewareVersionInfoRepo.GetAllAsync(cancellationTokenSource, null, null, "", true, context).ConfigureAwait(true).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002 // Avoid problematic synchronous waits
                    }
                    catch (Exception ex)
                    {
                        throw new Exception($"The '{versionTableName}' table could not be read. If the gcap schema isn't installed in the adapter database, install it with the Cloud Analytics Publisher's cumulative schema creation script; otherwise check the connection and that this login can read the table.", ex);
                    }
                }

                var currentGcapVersion = CheckVersion(dbGcapMiddlewareVersionInfos);
                logger.Info($"******** APPLICATION INFO: [Application Name: '{applicationName}' | Application Version: '{applicationVersion}' | Cloud Analytics Publisher Database Schema: '{GcapDatabaseObjectNames.SchemaName}' | Cloud Analytics Publisher Database Version: '{currentGcapVersion.DatabaseVersion}']");
            }
            catch (Exception ex)
            {
                exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"An exception was encountered while attempting to validate the Cloud Analytics Publisher database version in schema '{GcapDatabaseObjectNames.SchemaName}'.");
                throw;
            }
        }

        /// <summary>
        /// Returns the current version row, the newest by RecordCreationTimeUtc, then id, and throws unless it holds the
        /// required version. Upgrade scripts add a row each; the read returns them by id, and the current one is chosen
        /// by creation time first, as the upgrade scripts' own version guards choose it.
        /// </summary>
        /// <exception cref="Exception">There are no version rows, or the current one holds another version.</exception>
        internal static DbGcapMiddlewareVersionInfo CheckVersion(IEnumerable<DbGcapMiddlewareVersionInfo> dbGcapMiddlewareVersionInfos)
        {
            var currentGcapVersion = dbGcapMiddlewareVersionInfos
                .OrderBy(dbGcapMiddlewareVersionInfo => dbGcapMiddlewareVersionInfo.RecordCreationTimeUtc)
                .ThenBy(dbGcapMiddlewareVersionInfo => dbGcapMiddlewareVersionInfo.id)
                .LastOrDefault();
            if (currentGcapVersion == null)
            {
                throw new Exception($"No version information found in the '{versionTableName}' table. Please ensure that the gcap schema was installed with the Cloud Analytics Publisher's cumulative schema creation script.");
            }
            if (currentGcapVersion.DatabaseVersion != RequiredGcapDatabaseVersion)
            {
                throw new Exception($"The Cloud Analytics Publisher database version (schema '{GcapDatabaseObjectNames.SchemaName}') is '{currentGcapVersion.DatabaseVersion}', but the required version is '{RequiredGcapDatabaseVersion}'. Please update the gcap schema to the required version.");
            }
            return currentGcapVersion;
        }
    }
}
