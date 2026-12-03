using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using System;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The confirmation code: Crockford base32 of a SHA-256 over the findings and the ids, stable for one situation
    /// whatever the findings' order, different for any other, and read back ignoring case and spaces.
    /// </summary>
    public sealed class ConfirmationCodeTests
    {
        static readonly Guid GcapInstanceId = Guid.Parse("0f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a");
        static readonly GenerationFinding NoMarker = new(GenerationFindings.NoMarker, "gcap-destination=6b1f9c2e-4a7d-4e1b-9c3a-0d2e8f7a6b5c", "No marker.");
        static readonly GenerationFinding SourceDiffers = new(GenerationFindings.SourceDiffers, "marker=demo_fleet|today=other", "Another source.");

        static MarkerContent Marker() => MarkerContentTests.Sample() with { InstanceId = Guid.Parse("11111111-2222-4333-8444-555555555555") };

        [Fact]
        public void TheCode_IsTheFirst50BitsOfTheTextsSha256_InCrockfordBase32()
        {
            // Computed apart from this code: the SHA-256 of the canonical text below, its first 50 bits five at a time in
            // Crockford's alphabet.
            Assert.Equal("WN7XX28VQJ", ConfirmationCode.Compute([SourceDiffers, NoMarker], GcapInstanceId, null));
            Assert.Equal("XRM26RB69V", ConfirmationCode.Compute([SourceDiffers], GcapInstanceId, Marker()));
        }

        [Fact]
        public void TheText_SortsTheFindings_ThenNamesTheIds_EachLineEndedByLF()
        {
            Assert.Equal(
                "no-marker:gcap-destination=6b1f9c2e-4a7d-4e1b-9c3a-0d2e8f7a6b5c\nsource-differs:marker=demo_fleet|today=other\n0f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a\n\n\n\n\n",
                ConfirmationCode.CanonicalText([SourceDiffers, NoMarker], GcapInstanceId, null));
            Assert.Equal(
                "source-differs:marker=demo_fleet|today=other\n0f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a\n11111111-2222-4333-8444-555555555555\n6b1f9c2e-4a7d-4e1b-9c3a-0d2e8f7a6b5c\n20261022091500\n57\n",
                ConfirmationCode.CanonicalText([SourceDiffers], GcapInstanceId, Marker()));
        }

        [Fact]
        public void TheCode_IsStableForOneSituation_AndDifferentForAnyOther()
        {
            var code = ConfirmationCode.Compute([NoMarker, SourceDiffers], GcapInstanceId, Marker());
            Assert.Equal(ConfirmationCode.Length, code.Length);
            Assert.All(code, character => Assert.Contains(character, "0123456789ABCDEFGHJKMNPQRSTVWXYZ"));
            Assert.Equal(code, ConfirmationCode.Compute([SourceDiffers, NoMarker], GcapInstanceId, Marker()));

            var others = new[]
            {
                ConfirmationCode.Compute([NoMarker], GcapInstanceId, Marker()),
                ConfirmationCode.Compute([NoMarker, SourceDiffers with { Values = "marker=demo_fleet|today=another" }], GcapInstanceId, Marker()),
                ConfirmationCode.Compute([NoMarker, SourceDiffers], Guid.NewGuid(), Marker()),
                ConfirmationCode.Compute([NoMarker, SourceDiffers], GcapInstanceId, null),
                ConfirmationCode.Compute([NoMarker, SourceDiffers], GcapInstanceId, Marker() with { InstanceId = Guid.NewGuid() }),
                ConfirmationCode.Compute([NoMarker, SourceDiffers], GcapInstanceId, Marker() with { DestinationId = Guid.NewGuid() }),
                ConfirmationCode.Compute([NoMarker, SourceDiffers], GcapInstanceId, Marker() with { Generation = 20261022091501 }),
                // Every marker write raises its version, so a code is spent once the new generation is reserved.
                ConfirmationCode.Compute([NoMarker, SourceDiffers], GcapInstanceId, Marker() with { Version = 58 }),
            };
            Assert.DoesNotContain(code, others);
            Assert.Equal(others.Length, others.Distinct(StringComparer.Ordinal).Count());

            // The description is for people; it isn't hashed.
            Assert.Equal(code, ConfirmationCode.Compute([NoMarker with { Description = "Said otherwise." }, SourceDiffers], GcapInstanceId, Marker()));
        }

        [Theory]
        [InlineData("WN7XX28VQJ", true)]
        [InlineData("wn7xx28vqj", true)]
        [InlineData("  WN7XX28VQJ\t", true)]
        [InlineData("WN7XX28VQ", false)]
        [InlineData("WN7XX28VQJK", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Matches_IgnoresCaseAndSurroundingSpaces(string setting, bool matches)
        {
            Assert.Equal(matches, ConfirmationCode.Matches(setting, "WN7XX28VQJ"));
        }
    }
}
