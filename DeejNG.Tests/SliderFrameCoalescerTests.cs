using DeejNG.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DeejNG.Tests
{
    // Replays serial traffic against the coalescer with a fake FIFO dispatcher, the way
    // HandleSliderData and HandleButtonPress use it, and records what the UI thread applies.
    public class SliderFrameCoalescerTests
    {
        private sealed class Harness
        {
            public readonly SliderFrameCoalescer Coalescer = new();
            private readonly Queue<Action> _dispatcher = new();
            public readonly List<string> Applied = new();

            // HandleSliderData
            public void Slider(string value)
            {
                var token = Coalescer.Offer(new[] { value });
                if (token == null) return;
                _dispatcher.Enqueue(() =>
                {
                    var frame = Coalescer.TakeForUpdate(token.Value);
                    if (frame != null) Applied.Add("slider " + frame[0]);
                });
            }

            // HandleButtonPress
            public void Button(bool pressed)
            {
                var before = Coalescer.TakeBeforeButton();
                _dispatcher.Enqueue(() =>
                {
                    if (before != null) Applied.Add("slider " + before[0]);
                    Applied.Add(pressed ? "press" : "release");
                });
            }

            public int Queued => _dispatcher.Count;

            public void RunUiThread()
            {
                while (_dispatcher.Count > 0) _dispatcher.Dequeue()();
            }
        }

        [Fact]
        public void BusyUiThread_OnlyNewestFrameIsApplied()
        {
            var h = new Harness();
            for (int i = 0; i < 100; i++) h.Slider(i.ToString());

            Assert.Equal(1, h.Queued);
            h.RunUiThread();

            Assert.Equal(new[] { "slider 99" }, h.Applied);
        }

        [Fact]
        public void IdleUiThread_EveryFrameIsApplied()
        {
            var h = new Harness();
            for (int i = 0; i < 5; i++)
            {
                h.Slider(i.ToString());
                h.RunUiThread();
            }

            Assert.Equal(Enumerable.Range(0, 5).Select(i => "slider " + i), h.Applied);
        }

        [Fact]
        public void FrameArrivingAfterUpdateRan_QueuesAnotherUpdate()
        {
            var h = new Harness();
            h.Slider("a");
            h.RunUiThread();
            h.Slider("b");

            Assert.Equal(1, h.Queued);
            h.RunUiThread();
            Assert.Equal(new[] { "slider a", "slider b" }, h.Applied);
        }

        // The review finding: movement made while a hold-layer button was held must be applied
        // between press and release, even when the UI thread is backed up throughout.
        [Fact]
        public void BusyUiThread_SliderMovesWhileHeldStayBetweenPressAndRelease()
        {
            var h = new Harness();
            h.Slider("before-1");
            h.Slider("before-2");
            h.Button(pressed: true);
            h.Slider("held-1");
            h.Slider("held-2");
            h.Button(pressed: false);
            h.Slider("after-1");
            h.Slider("after-2");

            h.RunUiThread();

            Assert.Equal(new[]
            {
                "slider before-2",
                "press",
                "slider held-2",
                "release",
                "slider after-2"
            }, h.Applied);
        }

        [Fact]
        public void UpdateQueuedBeforeButton_DoesNotApplyFrameFromAfterButton()
        {
            var h = new Harness();
            h.Slider("before");          // queues update U1
            h.Button(pressed: true);     // takes "before", invalidates U1
            h.Slider("after");           // must queue a fresh update behind the press

            h.RunUiThread();             // U1 runs first and must not take "after"

            Assert.Equal(new[] { "slider before", "press", "slider after" }, h.Applied);
        }

        [Fact]
        public void ButtonWithNoPendingFrame_AppliesNothingExtra()
        {
            var h = new Harness();
            h.Slider("x");
            h.RunUiThread();
            h.Button(pressed: true);
            h.Button(pressed: false);
            h.RunUiThread();

            Assert.Equal(new[] { "slider x", "press", "release" }, h.Applied);
        }

        [Fact]
        public async Task ConcurrentProducerAndConsumer_NeverLosesTheFinalFrame()
        {
            var coalescer = new SliderFrameCoalescer();
            var queue = new System.Collections.Concurrent.BlockingCollection<long>();
            string? lastApplied = null;
            const int frames = 20000;

            var consumer = Task.Run(() =>
            {
                foreach (var token in queue.GetConsumingEnumerable())
                {
                    var frame = coalescer.TakeForUpdate(token);
                    if (frame != null) lastApplied = frame[0];
                }
            });

            for (int i = 0; i < frames; i++)
            {
                var token = coalescer.Offer(new[] { i.ToString() });
                if (token != null) queue.Add(token.Value);
                if (i % 997 == 0) Thread.Yield();
            }
            queue.CompleteAdding();
            await consumer.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal((frames - 1).ToString(), lastApplied);
        }
    }
}
