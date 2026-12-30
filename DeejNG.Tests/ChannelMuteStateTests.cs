using DeejNG.Models;
using DeejNG.Services;
using System.Collections.Generic;
using Xunit;

namespace DeejNG.Tests
{
    public class ChannelMuteStateTests
    {
        private static readonly AudioTarget Chrome = new() { Name = "chrome" };
        private static readonly AudioTarget Spotify = new() { Name = "spotify" };
        private static readonly AudioTarget Unmapped = new() { Name = "unmapped" };
        private static readonly List<AudioTarget> Both = new() { Spotify, Chrome };

        [Fact]
        public void MutingOneApp_LeavesTheOtherAndTheSliderUnmuted()
        {
            var state = new ChannelMuteState();
            state.SetTarget(Chrome, true);

            Assert.False(state.IsMuted(Both));
            Assert.Equal(1, state.MutedCount(Both));
            Assert.False(state.IsTargetMuted(Spotify));
        }

        [Fact]
        public void SliderMoveWhilePartlyMuted_DoesNotWriteAnyAppsMute()
        {
            var state = new ChannelMuteState();
            state.SetTarget(Chrome, true);

            Assert.Null(state.ForSliderMove(Chrome, Both));
            Assert.Null(state.ForSliderMove(Spotify, Both));
        }

        [Fact]
        public void SliderMoveWhileFullyMuted_KeepsEveryAppMuted()
        {
            var state = new ChannelMuteState();
            state.SetAll(true);

            Assert.True(state.ForSliderMove(Chrome, Both));
            Assert.True(state.ForSliderMove(Spotify, Both));
        }

        [Fact]
        public void EveryAppMutedSeparately_MutesTheSlider()
        {
            var state = new ChannelMuteState();
            state.SetTarget(Chrome, true);
            state.SetTarget(Spotify, true);

            Assert.True(state.IsMuted(Both));
        }

        [Fact]
        public void UnmutingOneAppOnAMutedSlider_LeavesTheOtherMuted()
        {
            var state = new ChannelMuteState();
            state.SetAll(true);
            state.SetTarget(Chrome, false);

            Assert.False(state.IsMuted(Both));
            Assert.True(state.IsTargetMuted(Spotify));
            Assert.Null(state.ForSliderMove(Spotify, Both));
        }

        [Fact]
        public void SettingTheWholeSlider_OverridesSeparateStates()
        {
            var state = new ChannelMuteState();
            state.SetTarget(Chrome, true);
            state.SetAll(true);
            Assert.Equal(2, state.MutedCount(Both));

            state.SetAll(false);
            Assert.Equal(0, state.MutedCount(Both));
        }

        [Fact]
        public void SingleAppSlider_FollowsThatApp()
        {
            var only = new List<AudioTarget> { Chrome };
            var state = new ChannelMuteState();
            state.SetTarget(new AudioTarget { Name = " CHROME " }, true);

            Assert.True(state.IsMuted(only));
        }

        // Global mute toggles on "is any slider unmuted", so an empty slider must remember it was muted
        [Fact]
        public void EmptySlider_RemembersWholeSliderMute()
        {
            var state = new ChannelMuteState();
            state.SetAll(true);

            Assert.True(state.IsMuted(new List<AudioTarget>()));
        }

        [Fact]
        public void RemovedTarget_LosesItsState()
        {
            var state = new ChannelMuteState();
            state.SetTarget(Chrome, true);
            state.Retain(new[] { Spotify });

            Assert.False(state.IsTargetMuted(Chrome));
        }

        // Windows sends no per-app reports for these, so the slider still writes its own state
        [Fact]
        public void NonAppTarget_StillGetsTheSlidersState()
        {
            var targets = new List<AudioTarget> { Chrome, Unmapped };
            var state = new ChannelMuteState();
            state.SetTarget(Chrome, true);

            Assert.False(state.ForSliderMove(Unmapped, targets));
        }

        [Fact]
        public void DeviceAndAppWithTheSameName_AreSeparate()
        {
            var state = new ChannelMuteState();
            state.SetTarget(new AudioTarget { Name = "chrome", IsOutputDevice = true }, true);

            Assert.False(state.IsTargetMuted(Chrome));
        }
    }
}
