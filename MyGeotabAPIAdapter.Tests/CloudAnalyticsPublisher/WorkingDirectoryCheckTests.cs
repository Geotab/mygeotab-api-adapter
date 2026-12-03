using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using System;
using System.IO;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The working directory's start-up check: it creates a missing folder, holds its lock while the publisher runs so
    /// that a second publisher on the same folder refuses to start, refuses a folder it can't create, and leaves only the
    /// lock behind its probe.
    /// </summary>
    public sealed class WorkingDirectoryCheckTests : IDisposable
    {
        readonly string folder = Path.Combine(Path.GetTempPath(), "gcap-workdir-tests", Guid.NewGuid().ToString("N"));

        public WorkingDirectoryCheckTests()
        {
            Directory.CreateDirectory(folder);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        [Fact]
        public void AMissingFolder_IsCreated_AndOnlyTheLockIsLeftInIt()
        {
            var workingDirectory = Path.Combine(folder, "missing", "work");

            using (WorkingDirectoryCheck.Prepare(workingDirectory))
            {
                Assert.Equal([Path.Combine(workingDirectory, "publisher.lock")], Directory.GetFileSystemEntries(workingDirectory));
            }

            Assert.Equal([Path.Combine(workingDirectory, "publisher.lock")], Directory.GetFileSystemEntries(workingDirectory));
        }

        [Fact]
        public void ASecondPublisherOnTheSameFolder_IsRefused_UntilTheFirstReleasesIt()
        {
            var workingDirectory = Path.Combine(folder, "work");
            var first = WorkingDirectoryCheck.Prepare(workingDirectory);

            var exception = Assert.Throws<StartupRefusedException>(() => WorkingDirectoryCheck.Prepare(workingDirectory));
            // Another program holding the file reads the same, so the message says either may, and carries the
            // system's.
            var inner = Assert.IsAssignableFrom<IOException>(exception.InnerException);
            Assert.Equal($"The working directory {workingDirectory} can't be locked: another Cloud Analytics Publisher, or another program, may hold publisher.lock ({inner.Message}). Give each publisher its own PublisherSettings:WorkingDirectory.", exception.Message);

            first.Dispose();
            WorkingDirectoryCheck.Prepare(workingDirectory).Dispose();
        }

        [Fact]
        public void AWorkingDirectoryThatIsAFile_IsRefused()
        {
            var file = Path.Combine(folder, "work");
            File.WriteAllText(file, "not a folder");

            var exception = Assert.Throws<StartupRefusedException>(() => WorkingDirectoryCheck.Prepare(file));

            Assert.StartsWith($"The working directory {file} can't be created or written: ", exception.Message);
        }

        [Fact]
        public void OtherFilesInTheFolder_AreLeftAlone()
        {
            var workingDirectory = Path.Combine(folder, "shared");
            Directory.CreateDirectory(workingDirectory);
            var other = Path.Combine(workingDirectory, "notes.txt");
            File.WriteAllText(other, "kept");

            WorkingDirectoryCheck.Prepare(workingDirectory).Dispose();

            Assert.Equal("kept", File.ReadAllText(other));
            Assert.Equal(2, Directory.GetFileSystemEntries(workingDirectory).Length);
        }
    }
}
