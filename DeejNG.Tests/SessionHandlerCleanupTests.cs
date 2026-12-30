using DeejNG.Models;
using DeejNG.Services;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace DeejNG.Tests
{
    public class SessionHandlerCleanupTests
    {
        private static List<AudioTarget> Channel(params string[] names) =>
            names.Select(n => new AudioTarget { Name = n }).ToList();

        // The review finding: cleanup only looked at each channel's first target, so a
        // secondary app's handler was unregistered and its external mute changes were lost.
        [Fact]
        public void SecondaryAppOnMultiTargetChannel_IsKept()
        {
            var channels = new[] { Channel("spotify", "chrome"), Channel("discord") };
            var mapped = SessionHandlerCleanup.MappedApplications(channels);

            var stale = SessionHandlerCleanup.SelectStale(new[] { "spotify", "chrome", "discord" }, mapped);

            Assert.Empty(stale);
        }

        [Fact]
        public void EverythingRegisteredFromTheSameChannels_SurvivesCleanup()
        {
            // SyncMuteStates registers from MappedApplications, so cleanup must keep all of it
            var channels = new[] { Channel("Spotify", " Chrome "), Channel("system"), Channel("unmapped", "vlc") };
            var registered = SessionHandlerCleanup.MappedApplications(channels);

            Assert.Empty(SessionHandlerCleanup.SelectStale(registered, SessionHandlerCleanup.MappedApplications(channels)));
        }

        [Fact]
        public void AppNoLongerOnAnyChannel_IsStale()
        {
            var mapped = SessionHandlerCleanup.MappedApplications(new[] { Channel("spotify") });

            var stale = SessionHandlerCleanup.SelectStale(new[] { "spotify", "chrome" }, mapped);

            Assert.Equal(new[] { "chrome" }, stale);
        }

        [Fact]
        public void MatchingIsCaseInsensitive()
        {
            var mapped = SessionHandlerCleanup.MappedApplications(new[] { Channel("Spotify") });

            Assert.Empty(SessionHandlerCleanup.SelectStale(new[] { "spotify" }, mapped));
        }

        [Fact]
        public void InputDevicesAndBlankNames_AreNotMappedApplications()
        {
            var channels = new[]
            {
                new List<AudioTarget>
                {
                    new AudioTarget { Name = "Microphone (USB)", IsInputDevice = true },
                    new AudioTarget { Name = "  " },
                    new AudioTarget { Name = "obs64" }
                }
            };

            var mapped = SessionHandlerCleanup.MappedApplications(channels);

            Assert.Equal(new[] { "obs64" }, mapped.ToArray());
        }
    }
}
