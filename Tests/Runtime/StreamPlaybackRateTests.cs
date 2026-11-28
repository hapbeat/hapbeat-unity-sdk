using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using NUnit.Framework;

namespace Hapbeat.Tests
{
    /// <summary>
    /// Playback rate of a stream source (contracts sdk-multi-stream.md §5.11, §7.13; DEC-113): the read position
    /// advances by the rate per output frame and neighbouring frames are interpolated linearly. Records packets
    /// only: no network client, no hardware, no audio.
    /// </summary>
    public sealed class StreamPlaybackRateTests
    {
        private sealed class Sink : IHapbeatEndpointStreamPacketSink
        {
            private readonly object _lock = new object();
            public readonly List<uint> BeginGenerations = new List<uint>();
            private readonly List<(uint generation, byte[] pcm)> _packets = new List<(uint, byte[])>();
            public void Begin(IPEndPoint endpoint, HapbeatProtocol.StreamSessionIdentity identity, ushort rate, byte channels,
                byte format, uint total, float gain, string target)
            { lock (_lock) if (!BeginGenerations.Contains(identity.Generation)) BeginGenerations.Add(identity.Generation); }
            public void Data(IPEndPoint endpoint, HapbeatProtocol.StreamSessionIdentity identity, uint byteOffset,
                byte[] audioData, int offset, int length)
            {
                var copy = new byte[length];
                Buffer.BlockCopy(audioData, offset, copy, 0, length);
                lock (_lock) _packets.Add((identity.Generation, copy));
            }
            public void End(IPEndPoint endpoint, HapbeatProtocol.StreamSessionIdentity identity) { }
            public int Count { get { lock (_lock) return _packets.Count; } }
            public int Begins { get { lock (_lock) return BeginGenerations.Count; } }
            public List<(uint generation, byte[] pcm)> Snapshot() { lock (_lock) return new List<(uint, byte[])>(_packets); }
        }

        private static readonly HapbeatClient.StreamEndpoint Endpoint =
            new HapbeatClient.StreamEndpoint(new IPEndPoint(IPAddress.Parse("192.0.2.10"), 7700), "player_1/pos_l_arm/group_1");

        private static HapbeatEndpointStreamMixer Create(Sink sink, float sendAhead = 0.01f) =>
            new HapbeatEndpointStreamMixer(sink, _ => new List<HapbeatClient.StreamEndpoint> { Endpoint }, () => sendAhead, _ => { });

        // ---------------------------------------------------------------- rate 1: unchanged output

        // FNV-1a 64 of the first packets of fixed single-source scenarios, captured from the SDK before the playback
        // rate existed (1.0.1, release/1.0 8e459ed). Rate 1 must give the same bytes.
        private static readonly (string name, int rate, int frames, int channels, bool loop, float gain, ulong hash)[] Golden =
        {
            ("s16_loop_mono", 16000, 1600, 1, true, 0.8f, 0x2E512D2A8935EA45UL),
            ("s48_loop_mono", 48000, 4800, 1, true, 1f, 0x4407880913B0DEC5UL),
            ("s44_once_stereo", 44100, 11025, 2, false, 1f, 0x88166C953A28AD09UL),
            ("s8_once_stereo", 8000, 2000, 2, false, 0.7f, 0xAED2EBA0D45988DFUL),
            ("s16_once_mono", 16000, 3000, 1, false, 1f, 0x418DEA707A9F5059UL),
        };

        [Test]
        public void RateOne_IsBitIdenticalToTheOutputBeforePlaybackRate()
        {
            foreach (var c in Golden)
            {
                var sink = new Sink();
                using (var mixer = Create(sink))
                {
                    var playback = mixer.AddSamples(Sines(c.rate, c.frames, c.channels, 100, 70, 0.6f, 0.3, 1.1),
                        c.rate, c.channels, c.gain, c.gain, "*/pos_l_arm", c.loop);
                    Assert.AreEqual(1f, playback.PlaybackRate);
                    WaitFor(() => c.loop ? sink.Count >= 40 : playback.IsStopped);
                    Thread.Sleep(30);
                    ulong hash = Fnv(sink.Snapshot(), c.loop ? 40 : int.MaxValue);
                    TestContext.WriteLine($"{c.name}: 0x{hash:X16}UL");
                    Assert.AreEqual(c.hash, hash, c.name);
                }
            }
        }

        // ---------------------------------------------------------------- rate 2 / 0.5: frequency and length

        [TestCase(2f)]
        [TestCase(0.5f)]
        public void Rate_ScalesFrequencyAndLength_OfA100HzOneShot(float rate)
        {
            const int frames = 3200; // 200 ms of 100 Hz at 16 kHz
            var sink = new Sink();
            using var mixer = Create(sink);
            var playback = mixer.AddSamples(Sines(16000, frames, 1, 100, 0, 0.5f, Math.PI / 2, 0), 16000, 1, 1f, 1f,
                "*/pos_l_arm", false, playbackRate: rate);
            WaitFor(() => playback.IsStopped, 3000);
            float[] left = Left(sink.Snapshot());
            int first = Array.FindIndex(left, v => Math.Abs(v) > 0.01f);
            int last = Array.FindLastIndex(left, v => Math.Abs(v) > 0.01f);
            int length = last - first + 1;
            double seconds = length / 16000.0;
            double hz = RisingZeroCrossings(left, first, last) / seconds;
            TestContext.WriteLine($"rate {rate}: {length} frames ({frames / rate:F0} expected), {hz:F1} Hz ({100 * rate} expected)");
            Assert.That(length, Is.InRange(frames / rate - 4, frames / rate + 2), "length / rate");
            Assert.That(hz, Is.InRange(100 * rate * 0.93, 100 * rate * 1.07), "frequency × rate");
        }

        [Test]
        public void PlaybackRate_IsClamped_AndNonFiniteIsOne()
        {
            Assert.AreEqual(0.25f, HapbeatStreamPlayback.ClampPlaybackRate(0f));
            Assert.AreEqual(4f, HapbeatStreamPlayback.ClampPlaybackRate(10f));
            Assert.AreEqual(1.5f, HapbeatStreamPlayback.ClampPlaybackRate(1.5f));
            Assert.AreEqual(1f, HapbeatStreamPlayback.ClampPlaybackRate(float.NaN));
            Assert.AreEqual(1f, HapbeatStreamPlayback.ClampPlaybackRate(float.PositiveInfinity));
            var sink = new Sink();
            using var mixer = Create(sink);
            var playback = mixer.AddSamples(new float[160], 16000, 1, 1f, 1f, "*/pos_l_arm", true, playbackRate: 9f);
            Assert.AreEqual(4f, playback.PlaybackRate);
            playback.PlaybackRate = -3f;
            Assert.AreEqual(0.25f, playback.PlaybackRate);
        }

        // ---------------------------------------------------------------- loop seam and changes while playing

        [Test]
        public void Loop_AtAFractionalRate_HasNoStepAtItsSeam()
        {
            // 10 periods of 100 Hz in 1600 frames: the loop is seamless at rate 1, and must stay so at 1.37
            // (the last frame is interpolated towards the first).
            var sink = new Sink();
            using var mixer = Create(sink);
            mixer.AddSamples(Sines(16000, 1600, 1, 100, 0, 0.5f, 0.2, 0), 16000, 1, 1f, 1f, "*/pos_l_arm", true,
                playbackRate: 1.37f);
            WaitFor(() => sink.Count >= 40);
            float[] left = Left(sink.Snapshot());
            float maxStep = MaxStep(left, 0, left.Length);
            float expected = 0.5f * (float)(2 * Math.PI * 100 * 1.37 / 16000); // largest slope of the sine per frame
            TestContext.WriteLine($"max step {maxStep:F5}, sine slope {expected:F5}");
            Assert.That(maxStep, Is.LessThan(expected * 1.1f));
        }

        [Test]
        public void ChangingTheRateWhilePlaying_KeepsTheReadPositionContinuous()
        {
            var sink = new Sink();
            using var mixer = Create(sink);
            var playback = mixer.AddSamples(Sines(16000, 1600, 1, 100, 0, 0.5f, 0.2, 0), 16000, 1, 1f, 1f,
                "*/pos_l_arm", true);
            WaitFor(() => sink.Count >= 15);
            int changedAt = sink.Count;
            playback.PlaybackRate = 2f;
            WaitFor(() => sink.Count >= changedAt + 30);
            var packets = sink.Snapshot();
            float[] before = Left(packets.GetRange(0, changedAt - 1));
            float[] after = Left(packets.GetRange(changedAt + 2, packets.Count - changedAt - 2));
            float[] all = Left(packets);
            float steadyBefore = MaxStep(before, 0, before.Length);
            float steadyAfter = MaxStep(after, 0, after.Length);
            float overall = MaxStep(all, 0, all.Length);
            double hzAfter = RisingZeroCrossings(after, 0, after.Length - 1) / (after.Length / 16000.0);
            TestContext.WriteLine($"steady {steadyBefore:F5} -> {steadyAfter:F5}, overall {overall:F5}, {hzAfter:F1} Hz after");
            Assert.That(overall, Is.LessThan(Math.Max(steadyBefore, steadyAfter) * 1.1f), "no jump at the block where the rate changed");
            Assert.That(hzAfter, Is.InRange(186, 214), "200 Hz after the change");
        }

        // ---------------------------------------------------------------- re-splice (§6.14) with a rate

        [Test]
        public void ReSplice_PutsARatedSourceBackExactlyWhereTheResentBlockBegan()
        {
            // The bed is a sawtooth on the left channel only, so the first sample of a block shows where the block
            // began reading. Its rate changes from 1 to 1.3 just before the one-shot arrives: of the blocks still
            // queued, the earlier ones advanced 160 frames and the later ones 208, so "blocks × length × current
            // rate" would land between block starts. The re-sent block must begin exactly where an old one began.
            const int bedFrames = 1000;
            var bed = new float[bedFrames * 2];
            for (int i = 0; i < bedFrames; i++) bed[i * 2] = 0.1f + 0.8f * i / bedFrames;
            var shot = new float[800 * 2];
            for (int i = 0; i < 800; i++) shot[i * 2 + 1] = 0.5f;

            var sink = new Sink();
            using var mixer = Create(sink, 0.05f);
            var bedPlayback = mixer.AddSamples(bed, 16000, 2, 1f, 1f, "*/pos_l_arm", true);
            Thread.Sleep(200);
            bedPlayback.PlaybackRate = 1.3f;
            Thread.Sleep(25);
            mixer.AddSamples(shot, 16000, 2, 1f, 1f, "*/pos_l_arm", false);
            WaitFor(() => sink.Begins == 2 && sink.Snapshot().FindAll(p => p.generation == sink.BeginGenerations[1]).Count >= 3);

            var packets = sink.Snapshot();
            uint oldGeneration = sink.BeginGenerations[0], newGeneration = sink.BeginGenerations[1];
            var old = packets.FindAll(p => p.generation == oldGeneration);
            var resent = packets.FindAll(p => p.generation == newGeneration);
            float resentStart = Read(resent[0].pcm, 0, 0);
            int match = old.FindLastIndex(p => Read(p.pcm, 0, 0) == resentStart);
            float shotPeak = 0f;
            for (int frame = 0; frame < resent[0].pcm.Length / 4; frame++) shotPeak = Math.Max(shotPeak, Read(resent[0].pcm, frame, 1));
            TestContext.WriteLine($"old generation {old.Count} blocks; the first re-sent block begins where old block {match} began");
            Assert.That(match, Is.GreaterThanOrEqualTo(old.Count - 10), "the bed restarts at the start of a block it already sent");
            Assert.That(shotPeak, Is.GreaterThan(0.4f), "the one-shot is in within the first re-sent block");
        }

        // ---------------------------------------------------------------- binding output

        [Test]
        public void BindingOutput_KeepsTheSavedNumbersOfGainAndPan()
        {
            Assert.AreEqual(0, (int)BindingOutputParameter.StreamGain);
            Assert.AreEqual(1, (int)BindingOutputParameter.StreamPan);
            Assert.AreEqual(2, (int)BindingOutputParameter.StreamRate);
        }

        // ---------------------------------------------------------------- helpers

        private static float[] Sines(int rate, int frames, int channels, double f0, double f1, float amp,
            double phase0, double phase1)
        {
            var samples = new float[frames * channels];
            for (int i = 0; i < frames; i++)
            {
                samples[i * channels] = amp * (float)Math.Sin(2 * Math.PI * f0 * i / rate + phase0);
                if (channels == 2) samples[i * channels + 1] = amp * (float)Math.Sin(2 * Math.PI * f1 * i / rate + phase1);
            }
            return samples;
        }

        private static float Read(byte[] pcm, int frame, int channel) =>
            (short)(pcm[frame * 4 + channel * 2] | (pcm[frame * 4 + channel * 2 + 1] << 8)) / 32767f;

        private static float[] Left(List<(uint generation, byte[] pcm)> packets)
        {
            var values = new List<float>();
            foreach (var packet in packets)
                for (int frame = 0; frame < packet.pcm.Length / 4; frame++) values.Add(Read(packet.pcm, frame, 0));
            return values.ToArray();
        }

        private static bool SameLeft(float[] a, float[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static float MaxStep(float[] values, int from, int to)
        {
            float max = 0f;
            for (int i = from + 1; i < to; i++) max = Math.Max(max, Math.Abs(values[i] - values[i - 1]));
            return max;
        }

        private static int RisingZeroCrossings(float[] values, int from, int to)
        {
            int count = 0;
            for (int i = from + 1; i <= to; i++) if (values[i - 1] < 0f && values[i] >= 0f) count++;
            return count;
        }

        private static ulong Fnv(List<(uint generation, byte[] pcm)> packets, int count)
        {
            ulong hash = 14695981039346656037UL;
            for (int p = 0; p < Math.Min(count, packets.Count); p++)
                foreach (byte b in packets[p].pcm) { hash ^= b; hash *= 1099511628211UL; }
            return hash;
        }

        private static void WaitFor(Func<bool> condition, int timeoutMs = 3000)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow > until) Assert.Fail("timed out");
                Thread.Sleep(5);
            }
        }
    }
}
