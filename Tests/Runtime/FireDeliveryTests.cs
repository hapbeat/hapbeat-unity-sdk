using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Hapbeat.Tests
{
    /// <summary>
    /// <see cref="HapbeatDelivery"/> / <see cref="HapbeatFireTable"/>: in Fire mode a
    /// non-looping StreamClip listed in the table is sent as a PLAY of its device event
    /// (the stream's start gain, not capped at 1; same sequence number repeated) and returns a stopped handle;
    /// loops, unlisted clips and Stream mode stream as before. Every client here sends into a
    /// recording datagram sink or runs in No Network, so nothing leaves this PC.
    /// </summary>
    public sealed class FireDeliveryTests
    {
        private static readonly PropertyInfo InstanceProperty =
            typeof(HapbeatManager).GetProperty(nameof(HapbeatManager.Instance), BindingFlags.Static | BindingFlags.Public);

        private const string TableJson =
            "{\"version\":1,\"kit\":\"test-kit\",\"clips\":{\"shot\":\"test-kit.shot\",\"hum\":\"test-kit.hum\"}}";

        /// <summary>Records every datagram; written from the caller and from thread-pool resends.</summary>
        private sealed class RecordingSink : IHapbeatDatagramSink
        {
            private readonly List<byte[]> _packets = new List<byte[]>();

            public void Send(byte[] data, int length, IPEndPoint destination)
            {
                var copy = new byte[length];
                Buffer.BlockCopy(data, 0, copy, 0, length);
                lock (_packets) _packets.Add(copy);
            }

            public List<byte[]> Snapshot()
            {
                lock (_packets) return new List<byte[]>(_packets);
            }

            public List<byte[]> Plays() =>
                Snapshot().FindAll(p => p.Length > HapbeatProtocol.HEADER_SIZE && p[3] == HapbeatProtocol.CMD_PLAY);

            /// <summary>Wait (bounded) until at least <paramref name="count"/> PLAY datagrams arrived.</summary>
            public List<byte[]> WaitForPlays(int count, int timeoutMs = 2000)
            {
                var sw = Stopwatch.StartNew();
                List<byte[]> plays = Plays();
                while (plays.Count < count && sw.ElapsedMilliseconds < timeoutMs)
                {
                    Thread.Sleep(5);
                    plays = Plays();
                }
                return plays;
            }
        }

        private GameObject _managerGo;
        private HapbeatManager _manager;
        private HapbeatConfig _config;
        private HapbeatClient _noNetworkClient;
        private RecordingSink _sink;
        private GameObject _triggerGo;
        private HapbeatEventMap _map;
        private readonly List<AudioClip> _clips = new List<AudioClip>();
        private readonly List<HapbeatFired> _fired = new List<HapbeatFired>();

        [SetUp]
        public void SetUp()
        {
            Assert.IsNull(HapbeatManager.Instance, "precondition: no manager left over from another test");
            HapbeatDelivery.ResetForTests();
            HapbeatFireTable.SetForTests(TableJson);

            _config = ScriptableObject.CreateInstance<HapbeatConfig>();
            _config.noNetwork = true;
            _config.enableLogging = false;

            // Awake does not run in Edit Mode: initialize by hand through a No Network client,
            // then swap in a client that hands every datagram to the recording sink (no socket).
            _managerGo = new GameObject("HapbeatManager (test)");
            _manager = _managerGo.AddComponent<HapbeatManager>();
            typeof(HapbeatManager).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(_manager, _config);
            InstanceProperty.SetValue(null, _manager);
            typeof(HapbeatManager).GetMethod("Initialize", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(_manager, null);
            _noNetworkClient = _manager.Client;

            _sink = new RecordingSink();
            var client = new HapbeatClient(noNetwork: false, datagramSink: _sink);
            client.OpenBroadcast(7700);
            client.DispatchMainThreadCallbacks();
            typeof(HapbeatManager).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(_manager, client);
            Assert.IsFalse(client.HasSocket, "a test sink stands in for the socket");
            Assert.IsTrue(_manager.IsConnected);

            _map = ScriptableObject.CreateInstance<HapbeatEventMap>();
            _triggerGo = new GameObject("Trigger (test)");
            _fired.Clear();
            HapbeatManager.Fired += OnFired;
        }

        [TearDown]
        public void TearDown()
        {
            HapbeatManager.Fired -= OnFired;
            if (_manager != null)
            {
                Assert.IsFalse(_manager.Client == null || _manager.Client.HasSocket, "tests must not open a socket");
                typeof(HapbeatManager).GetMethod("Cleanup", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(_manager, null);
            }
            _noNetworkClient?.Dispose();
            InstanceProperty.SetValue(null, null);
            if (_triggerGo != null) Object.DestroyImmediate(_triggerGo);
            if (_managerGo != null) Object.DestroyImmediate(_managerGo);
            if (_map != null) Object.DestroyImmediate(_map);
            if (_config != null) Object.DestroyImmediate(_config);
            foreach (var clip in _clips) if (clip != null) Object.DestroyImmediate(clip);
            _clips.Clear();
            HapbeatFireTable.SetForTests(null);
            HapbeatDelivery.ResetForTests();
        }

        private void OnFired(HapbeatFired fired) => _fired.Add(fired);

        private AudioClip Clip(string name)
        {
            var clip = AudioClip.Create(name, 1600, 1, 16000, false);
            _clips.Add(clip);
            return clip;
        }

        private HapbeatUnityEventTrigger AddStreamTrigger(AudioClip clip, float gain, bool loop)
        {
            var entry = new HapbeatEventEntry
            {
                mode = HapticMode.StreamClip, streamClip = clip, displayName = clip.name,
                gain = gain, target = "player_1/pos_neck", loop = loop,
                delayOffsetSeconds = -1f, // cancels this device's AV offset: started at once
            };
            _map.entries.Add(entry);
            // One GameObject per trigger, under the fixture's root.
            var go = new GameObject($"Trigger {clip.name} (test)");
            go.transform.SetParent(_triggerGo.transform);
            var trigger = go.AddComponent<HapbeatUnityEventTrigger>();
            trigger.EditorSetupEntry(_map, entry.id);
            return trigger;
        }

        // ── Table ────────────────────────────────────────────────────────────

        [Test]
        public void Table_ReadsVersionKitAndClips()
        {
            Assert.IsTrue(HapbeatFireTable.TryParse(
                " {\"version\": 1, \"kit\": \"fps-kit\", \"extra\": [1, true, null, {\"a\": \"b\"}],\n" +
                "  \"clips\": {\"shot_recoil\": \"fps-kit.shot_recoil\", \"quote\\\"d\": \"fps-kit.q\\u0041\"}} ",
                out int version, out string kit, out Dictionary<string, string> clips, out string error), error);
            Assert.AreEqual(1, version);
            Assert.AreEqual("fps-kit", kit);
            Assert.AreEqual(2, clips.Count);
            Assert.AreEqual("fps-kit.shot_recoil", clips["shot_recoil"]);
            Assert.AreEqual("fps-kit.qA", clips["quote\"d"]);
        }

        [Test]
        public void Table_LooksUpByClipName()
        {
            Assert.AreEqual(2, HapbeatFireTable.Count);
            Assert.IsTrue(HapbeatFireTable.TryGetEventId(Clip("shot"), out string id));
            Assert.AreEqual("test-kit.shot", id);
            Assert.IsFalse(HapbeatFireTable.TryGetEventId(Clip("other"), out _));
            Assert.IsFalse(HapbeatFireTable.TryGetEventId(null, out _));
        }

        [TestCase("{\"version\":1,\"clips\":{\"shot\":3}}")]
        [TestCase("{\"version\":1,\"clips\":[]}")]
        [TestCase("{\"version\":1,\"clips\":{\"shot\":\"a\"}")]
        [TestCase("not json")]
        [TestCase("")]
        public void Table_Malformed_IsEmptyWithAWarning(string json)
        {
            LogAssert.Expect(LogType.Warning, new Regex("could not be read"));
            HapbeatFireTable.SetForTests(json);
            Assert.AreEqual(0, HapbeatFireTable.Count);
        }

        [Test]
        public void Table_OtherVersion_IsEmptyWithAWarning()
        {
            LogAssert.Expect(LogType.Warning, new Regex("version 2"));
            HapbeatFireTable.SetForTests("{\"version\":2,\"kit\":\"k\",\"clips\":{\"shot\":\"k.shot\"}}");
            Assert.AreEqual(0, HapbeatFireTable.Count);
        }

        // ── Settings ─────────────────────────────────────────────────────────

        [Test]
        public void Settings_DefaultsAndClamps()
        {
            Assert.AreEqual(HapbeatDelivery.HasFireFlag(Environment.GetCommandLineArgs())
                ? HapbeatDeliveryMode.Fire : HapbeatDeliveryMode.Stream, HapbeatDelivery.Mode);
            Assert.AreEqual(2, HapbeatDelivery.CommandRepeat);
            Assert.AreEqual(12f, HapbeatDelivery.CommandRepeatIntervalMs);
            HapbeatDelivery.CommandRepeat = 0;
            Assert.AreEqual(1, HapbeatDelivery.CommandRepeat);
            HapbeatDelivery.CommandRepeat = 9;
            Assert.AreEqual(3, HapbeatDelivery.CommandRepeat);
            HapbeatDelivery.CommandRepeatIntervalMs = -5f;
            Assert.AreEqual(0f, HapbeatDelivery.CommandRepeatIntervalMs);
        }

        [Test]
        public void CommandLineFlag_IsRecognizedCaseInsensitively()
        {
            Assert.IsTrue(HapbeatDelivery.HasFireFlag(new[] { "Game.exe", "-HapbeatDeliveryFire" }));
            Assert.IsTrue(HapbeatDelivery.HasFireFlag(new[] { "Game.exe", "-hapbeatdeliveryfire" }));
            Assert.IsFalse(HapbeatDelivery.HasFireFlag(new[] { "Game.exe", "-HapbeatDeliveryFireX" }));
            Assert.IsFalse(HapbeatDelivery.HasFireFlag(null));
        }

        // ── Branching in StreamAudioClip ─────────────────────────────────────

        [Test]
        public void StreamMode_ListedClip_Streams()
        {
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Stream;

            var playback = _manager.StreamAudioClip(Clip("shot"), 0.5f);

            Assert.IsNotNull(playback);
            Assert.IsFalse(playback.IsStopped, "Stream mode keeps the stream source");
            Assert.AreEqual(0, _sink.Plays().Count);
        }

        [Test]
        public void FireMode_Loop_StillStreams()
        {
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Fire;

            var playback = _manager.StreamAudioClip(Clip("hum"), 0.5f, null, loop: true);

            Assert.IsNotNull(playback);
            Assert.IsFalse(playback.IsStopped, "a loop is never replaced");
            Assert.AreEqual(0, _sink.Plays().Count);
            playback.Stop();
        }

        [Test]
        public void FireMode_UnlistedClip_StillStreams()
        {
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Fire;

            var playback = _manager.StreamAudioClip(Clip("not_on_device"), 0.5f);

            Assert.IsNotNull(playback);
            Assert.IsFalse(playback.IsStopped);
            Assert.AreEqual(0, _sink.Plays().Count);
        }

        [Test]
        public void FireMode_ListedOneShot_SendsPlay_AndReturnsAStoppedHandle()
        {
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Fire;
            HapbeatDelivery.CommandRepeat = 1;
            LogAssert.Expect(LogType.Log, new Regex("Fire delivery"));

            var playback = _manager.StreamAudioClip(Clip("shot"), 0.4f, "player_2");

            Assert.IsNotNull(playback, "callers get a handle, never null");
            Assert.IsTrue(playback.IsStopped);
            Assert.AreEqual(HapbeatStreamPlaybackStatus.Stopped, playback.Status);
            Assert.IsFalse(playback.IsActive);
            playback.Gain = 2f;   // no effect, must not throw
            playback.Pan = 1f;
            playback.Loop = true;
            playback.Stop();

            List<byte[]> plays = _sink.Plays();
            Assert.AreEqual(1, plays.Count, "the first PLAY goes out synchronously");
            ReadPlay(plays[0], out string eventId, out string target, out float gain, out float pan);
            Assert.AreEqual("test-kit.shot", eventId);
            Assert.AreEqual("player_2", target);
            Assert.AreEqual(0.4f, gain, 1e-6f);
            Assert.AreEqual(0f, pan, 1e-6f);
            Assert.AreEqual(1, _fired.Count, "one report per fire");
        }

        [Test]
        public void FireMode_Trigger_GainIsTheStreamsStartGain_NotCapped_AndPanIsKept()
        {
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Fire;
            HapbeatDelivery.CommandRepeat = 1;
            LogAssert.Expect(LogType.Log, new Regex("Fire delivery"));
            var loud = AddStreamTrigger(Clip("shot"), 0.8f, loop: false);
            loud.GainMultiplier = 1.5f;   // 0.8 × 1.5 = 1.2, sent as is
            loud.Pan = -0.5f;

            loud.Fire();

            Assert.AreEqual(1, _fired.Count, "Fired is raised once by the trigger, not again by the replacement");
            Assert.AreEqual(HapticMode.StreamClip, _fired[0].mode);
            Assert.IsNull(loud.ActivePlayback, "the stopped handle reads as nothing playing");
            List<byte[]> plays = _sink.Plays();
            Assert.AreEqual(1, plays.Count);
            ReadPlay(plays[0], out string eventId, out string target, out float gain, out float pan);
            Assert.AreEqual("test-kit.shot", eventId);
            Assert.AreEqual("player_1/pos_neck", target);
            Assert.AreEqual(1.2f, gain, 1e-6f, "PLAY gain is not capped at 1");
            Assert.AreEqual(-0.5f, pan, 1e-6f, "the trigger's pan reaches the PLAY");

            var quiet = AddStreamTrigger(Clip("hum"), 0.5f, loop: false);
            quiet.GainMultiplier = 0.8f;  // 0.5 × 0.8 = 0.4, as the stream would start
            quiet.Fire();
            plays = _sink.Plays();
            Assert.AreEqual(2, plays.Count);
            ReadPlay(plays[1], out eventId, out _, out gain, out _);
            Assert.AreEqual("test-kit.hum", eventId);
            Assert.AreEqual(0.4f, gain, 1e-6f);
        }

        [Test]
        public void SameEntrySameGain_FireAndStream_UseTheSameValue()
        {
            // Stream: the trigger's PCM multiplier.
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Stream;
            var streamed = AddStreamTrigger(Clip("shot"), 1.5f, loop: false);
            streamed.Fire();
            Assert.IsNotNull(streamed.ActivePlayback, "Stream mode streams");
            float streamGain = streamed.ActivePlayback.Gain;
            streamed.Stop();

            // Fire: the same entry gain as a PLAY.
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Fire;
            HapbeatDelivery.CommandRepeat = 1;
            LogAssert.Expect(LogType.Log, new Regex("Fire delivery"));
            var fired = AddStreamTrigger(Clip("shot"), 1.5f, loop: false);
            fired.Fire();
            List<byte[]> plays = _sink.Plays();
            Assert.AreEqual(1, plays.Count);
            ReadPlay(plays[0], out _, out _, out float playGain, out _);

            Assert.AreEqual(1.5f, streamGain, 1e-6f, "the stream multiplies the PCM by 1.5");
            Assert.AreEqual(1.5f, playGain, 1e-6f, "the PLAY carries 1.5");
        }

        [TestCase(-0.5f)]
        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        public void FireMode_NegativeOrNonFiniteGain_SendsZero(float value)
        {
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Fire;
            HapbeatDelivery.CommandRepeat = 1;
            LogAssert.Expect(LogType.Log, new Regex("Fire delivery"));

            _manager.StreamAudioClip(Clip("shot"), value);

            List<byte[]> plays = _sink.Plays();
            Assert.AreEqual(1, plays.Count);
            ReadPlay(plays[0], out _, out _, out float gain, out _);
            Assert.AreEqual(0f, gain);
        }

        [Test]
        public void FireMode_LoopTrigger_Streams()
        {
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Fire;
            var trigger = AddStreamTrigger(Clip("hum"), 0.5f, loop: true);

            trigger.Fire();

            Assert.AreEqual(1, _fired.Count);
            Assert.IsNotNull(trigger.ActivePlayback, "the loop streams");
            Assert.AreEqual(0, _sink.Plays().Count);
            trigger.Stop();
        }

        [Test]
        public void FireMode_RepeatsThePlay_WithTheSameSequenceNumber()
        {
            HapbeatDelivery.Mode = HapbeatDeliveryMode.Fire;
            HapbeatDelivery.CommandRepeat = 3;
            HapbeatDelivery.CommandRepeatIntervalMs = 5f;
            LogAssert.Expect(LogType.Log, new Regex("Fire delivery"));

            _manager.StreamAudioClip(Clip("shot"), 0.5f);

            List<byte[]> plays = _sink.WaitForPlays(3);
            Assert.AreEqual(3, plays.Count);
            CollectionAssert.AreEqual(plays[0], plays[1], "a repeat is the identical datagram");
            CollectionAssert.AreEqual(plays[0], plays[2]);
            Thread.Sleep(50);
            Assert.AreEqual(3, _sink.Plays().Count, "no more than CommandRepeat copies");
        }

        // ── Client resend ────────────────────────────────────────────────────

        [Test]
        public void Client_SendPlayRepeated_SameSeq_AndNextCommandAdvances()
        {
            var sink = new RecordingSink();
            var client = new HapbeatClient(noNetwork: false, datagramSink: sink);
            client.OpenBroadcast(7700);
            try
            {
                ushort seq = client.SendPlayRepeated("kit.hit", 0.5f, null, 0f, 2, 5f);
                List<byte[]> plays = sink.WaitForPlays(2);
                Assert.AreEqual(2, plays.Count);
                Assert.AreEqual(seq, ReadSeq(plays[0]));
                Assert.AreEqual(seq, ReadSeq(plays[1]));

                client.SendPlay("kit.hit", 0, 1f);
                plays = sink.Plays();
                Assert.AreEqual(3, plays.Count);
                Assert.AreNotEqual(seq, ReadSeq(plays[2]), "an ordinary PLAY takes the next sequence number");
            }
            finally
            {
                client.Dispose();
            }
        }

        [Test]
        public void Client_SendPlayRepeated_Delay_SendsNothingAtOnce()
        {
            var sink = new RecordingSink();
            var client = new HapbeatClient(noNetwork: false, datagramSink: sink);
            client.OpenBroadcast(7700);
            try
            {
                client.SendPlayRepeated("kit.hit", 0.5f, null, 0f, 2, 5f, delaySeconds: 0.05);
                Assert.AreEqual(0, sink.Plays().Count, "the delayed PLAY does not block or send on the caller");
                Assert.AreEqual(2, sink.WaitForPlays(2).Count);
            }
            finally
            {
                client.Dispose();
            }
        }

        [Test]
        public void Client_SendPlayRepeated_AfterDispose_SendsNoRepeat()
        {
            var sink = new RecordingSink();
            var client = new HapbeatClient(noNetwork: false, datagramSink: sink);
            client.OpenBroadcast(7700);

            client.SendPlayRepeated("kit.hit", 0.5f, null, 0f, 3, 20f);
            client.Dispose();
            Thread.Sleep(100);

            Assert.AreEqual(1, sink.Plays().Count, "repeats scheduled before Dispose are dropped");
        }

        [Test]
        public void Client_SendPlayRepeated_NoNetwork_SendsNothing()
        {
            var sink = new RecordingSink();
            var client = new HapbeatClient(noNetwork: true, datagramSink: sink);
            client.OpenBroadcast(7700);
            try
            {
                client.SendPlayRepeated("kit.hit", 0.5f, null, 0f, 2, 5f);
                var sw = Stopwatch.StartNew();
                while (client.SuppressedDatagramCount < 2 && sw.ElapsedMilliseconds < 2000) Thread.Sleep(5);

                Assert.AreEqual(2, client.SuppressedDatagramCount, "both copies reach the No Network drop point");
                Assert.AreEqual(0, sink.Snapshot().Count);
            }
            finally
            {
                client.Dispose();
            }
        }

        // ── Wire helpers ─────────────────────────────────────────────────────

        private static ushort ReadSeq(byte[] packet) => (ushort)(packet[4] | (packet[5] << 8));

        private static void ReadPlay(byte[] packet, out string eventId, out string target, out float gain, out float pan)
        {
            int offset = HapbeatProtocol.HEADER_SIZE;
            eventId = ReadCString(packet, ref offset);
            target = ReadCString(packet, ref offset);
            offset += 8; // target_time
            gain = ReadFloat32LE(packet, offset);
            pan = ReadFloat32LE(packet, offset + 4);
        }

        private static float ReadFloat32LE(byte[] buf, int offset)
        {
            byte[] bytes = new byte[4];
            Buffer.BlockCopy(buf, offset, bytes, 0, 4);
            if (!BitConverter.IsLittleEndian) Array.Reverse(bytes);
            return BitConverter.ToSingle(bytes, 0);
        }

        private static string ReadCString(byte[] buf, ref int offset)
        {
            int start = offset;
            while (buf[offset] != 0) offset++;
            string s = Encoding.UTF8.GetString(buf, start, offset - start);
            offset++;
            return s;
        }
    }
}
