using DeejNG.Services;
using System;
using Xunit;

namespace DeejNG.Tests
{
    public class ExternalMuteGuardTests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void NoLocalChange_ExternalChangeIsAccepted()
        {
            var guard = new ExternalMuteGuard();
            Assert.True(guard.ShouldAccept(reportedMute: true, currentMute: false, T0));
            Assert.True(guard.ShouldAccept(reportedMute: false, currentMute: true, T0));
        }

        // The review finding: a mute=false report from a volume set made just before a hardware
        // mute arrives after it. Accepting it would let the next slider frame unmute the app.
        [Fact]
        public void LateReportContradictingRecentLocalMute_IsRejected()
        {
            var guard = new ExternalMuteGuard(TimeSpan.FromMilliseconds(750));
            guard.RecordLocalChange(T0);

            Assert.False(guard.ShouldAccept(reportedMute: false, currentMute: true, T0.AddMilliseconds(40)));
        }

        [Fact]
        public void ReportAgreeingWithLocalChange_IsAccepted()
        {
            var guard = new ExternalMuteGuard(TimeSpan.FromMilliseconds(750));
            guard.RecordLocalChange(T0);

            Assert.True(guard.ShouldAccept(reportedMute: true, currentMute: true, T0.AddMilliseconds(40)));
        }

        [Fact]
        public void ExternalChangeAfterWindow_IsAccepted()
        {
            var guard = new ExternalMuteGuard(TimeSpan.FromMilliseconds(750));
            guard.RecordLocalChange(T0);

            Assert.True(guard.ShouldAccept(reportedMute: false, currentMute: true, T0.AddMilliseconds(750)));
            Assert.True(guard.ShouldAccept(reportedMute: false, currentMute: true, T0.AddSeconds(5)));
        }

        [Fact]
        public void NewLocalChange_RestartsTheWindow()
        {
            var guard = new ExternalMuteGuard(TimeSpan.FromMilliseconds(750));
            guard.RecordLocalChange(T0);
            guard.RecordLocalChange(T0.AddSeconds(2));

            Assert.False(guard.ShouldAccept(reportedMute: true, currentMute: false, T0.AddSeconds(2.1)));
        }
    }
}
