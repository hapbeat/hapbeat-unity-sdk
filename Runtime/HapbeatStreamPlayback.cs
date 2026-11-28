using System;
using System.Threading;
using UnityEngine;

namespace Hapbeat
{
    /// <summary>Observable outcome for a logical StreamClip source.</summary>
    public enum HapbeatStreamPlaybackStatus
    {
        Deferred,
        Active,
        Stopped,
    }

    /// <summary>
    /// Why a logical StreamClip has not started a wire stream yet. When the matching
    /// devices differ, the first of Superseded, LeaseUnavailable, UnknownClass,
    /// NoResolvedEndpoint is reported (sdk-multi-stream.md §3).
    /// </summary>
    public enum HapbeatStreamPlaybackDeferReason
    {
        None,
        /// <summary>No live device's address matches the target.</summary>
        NoResolvedEndpoint,
        /// <summary>A matching device has not answered this SDK's stream lease request yet.</summary>
        UnknownClass,
        /// <summary>A matching device has no usable stream lease (none issued, or it expired).</summary>
        LeaseUnavailable,
        /// <summary>
        /// Another application streamed to a matching device later. It is not taken back
        /// automatically: call <see cref="HapbeatManager.ReacquireStreamOwnership"/>.
        /// </summary>
        Superseded,
    }

    /// <summary>Stream format a device endpoint receives (stream-session.md "Receiver classification").</summary>
    public enum HapbeatStreamClass
    {
        /// <summary>No matched reply to this SDK's stream lease request yet.</summary>
        Unknown,
        /// <summary>Stream Gen 1: firmware before 0.5.0 (no lease).</summary>
        Gen1,
        /// <summary>Stream Gen 2: session stream with a device-issued lease.</summary>
        Gen2,
    }

    /// <summary>Stream lease of a <see cref="HapbeatStreamClass.Gen2"/> endpoint; <see cref="None"/> otherwise.</summary>
    public enum HapbeatStreamLeaseState
    {
        None,
        /// <summary>This SDK holds a usable lease.</summary>
        Valid,
        /// <summary>No usable lease (not issued, or expired); streams to the device defer.</summary>
        Unavailable,
        /// <summary>Another application took the device; see <see cref="HapbeatStreamPlaybackDeferReason.Superseded"/>.</summary>
        Superseded,
    }

    /// <summary>Stream state of one device endpoint (<see cref="HapbeatManager.GetStreamEndpoints"/>).</summary>
    public readonly struct HapbeatStreamEndpointInfo
    {
        /// <summary>The device's IPv4 address.</summary>
        public readonly System.Net.IPAddress Ip;
        /// <summary>The full device address its PONG reported (null when it reported none).</summary>
        public readonly string Address;
        public readonly HapbeatStreamClass StreamClass;
        public readonly HapbeatStreamLeaseState LeaseState;
        /// <summary>
        /// Firmware major from the device's CAPS: -1 = not known yet, 0 = the device has
        /// no CAPS (firmware 0.x).
        /// </summary>
        public readonly int CapsGeneration;

        public HapbeatStreamEndpointInfo(System.Net.IPAddress ip, string address,
            HapbeatStreamClass streamClass, HapbeatStreamLeaseState leaseState, int capsGeneration)
        {
            Ip = ip;
            Address = address;
            StreamClass = streamClass;
            LeaseState = leaseState;
            CapsGeneration = capsGeneration;
        }

        public override string ToString() =>
            $"{Ip} {Address ?? "(no address)"} {StreamClass} lease={LeaseState} caps={CapsGeneration}";
    }

    /// <summary>
    /// Handle to an active StreamClip playback. Exposes thread-safe runtime
    /// controls (<see cref="Gain"/>, <see cref="Pan"/>, <see cref="PlaybackRate"/>, <see cref="Loop"/>) that
    /// <see cref="HapbeatParameterBinding"/> can write to each frame for
    /// continuous haptic modulation.
    ///
    /// <para>
    /// The streaming scheduler (owned by <see cref="HapbeatManager"/>) reads these
    /// values per-chunk, applies them to the PCM samples before they hit the
    /// wire, and sends STREAM_DATA with the modulated audio. No protocol
    /// extension is required — dynamic volume / panning / playback rate are implemented
    /// entirely on the SDK side.
    /// </para>
    ///
    /// <para>
    /// Pan semantics: −1 = full left, 0 = centered, +1 = full right. Mono clips
    /// are upmixed to the stream's stereo output before this balance is applied.
    /// <b>Stereo balance (linear)</b> is used — center (pan = 0) is
    /// passthrough (gainL = gainR = 1.0), full pan attenuates the opposite
    /// channel to zero. This matches haptic intent: left / right actuators
    /// are physically separate on the body, so the audio-mixing
    /// "equal-power compensates for binaural summation" assumption doesn't
    /// apply — equal-power would silently attenuate every centered stereo
    /// clip by √½ ≈ 0.71 (~3 dB) versus the same clip played as mono.
    /// </para>
    /// </summary>
    public sealed class HapbeatStreamPlayback
    {
        private float _gain;
        private float _pan;
        private float _playbackRate;
        private int _loop;
        private int _stopped; // 0 = running, 1 = stopped
        private int _status = (int)HapbeatStreamPlaybackStatus.Deferred;
        private int _deferReason = (int)HapbeatStreamPlaybackDeferReason.NoResolvedEndpoint;
        private Action _onStopRequested;

        /// <summary>
        /// The gain the entry authored (clip_gain × entry.gain), captured at
        /// stream start. Not clamped: only <see cref="Gain"/> (the final product) is. <see cref="HapbeatParameterBinding"/>
        /// multiplies this by its modulation output so a bound stream is
        /// <c>BaselineGain × bindingOutput</c> — author intent ("full press
        /// = authored strength") is preserved regardless of which bindings
        /// are attached.
        /// </summary>
        public float BaselineGain { get; }

        /// <summary>Stable logical-source identifier for this playback lifetime.</summary>
        public string Id { get; }

        internal HapbeatStreamPlayback(float baselineGain, float initialGain,
            bool loop, Action onStopRequested = null)
        {
            Id = Guid.NewGuid().ToString("N");
            BaselineGain = baselineGain;
            _onStopRequested = onStopRequested;
            Volatile.Write(ref _gain, HapbeatGain.ToSendGain(initialGain));
            Volatile.Write(ref _pan, 0f);
            Volatile.Write(ref _playbackRate, 1f);
            Volatile.Write(ref _loop, loop ? 1 : 0);
            Volatile.Write(ref _stopped, 0);
        }

        /// <summary>
        /// Overall gain multiplier applied to every sample before sending: this source's
        /// sent value <c>clamp(clip_gain × app_gain, 0, 1)</c> (contracts
        /// sdk-multi-stream.md §5.5; STREAM_BEGIN itself carries gain 1.0).
        /// Thread-safe; the streaming scheduler reads this per chunk.
        /// Clamped to <c>[0, 1]</c> on write (<see cref="HapbeatGain.ToSendGain(float)"/>);
        /// NaN / infinity is written as 0.
        /// </summary>
        public float Gain
        {
            get => Volatile.Read(ref _gain);
            set => Volatile.Write(ref _gain, HapbeatGain.ToSendGain(value));
        }

        // Mathf.Clamp passes NaN through, and a NaN pan turns every mixed sample of
        // the endpoint into NaN. A non-finite value (e.g. a bound parameter divided
        // by zero) is treated as center.
        private static float FiniteOrZero(float value) =>
            float.IsNaN(value) || float.IsInfinity(value) ? 0f : value;

        /// <summary>
        /// Apply an external gain modulator as <c>Gain = BaselineGain × modulator</c>.
        /// Single shared entry point: <see cref="HapbeatTriggerBase.GainMultiplier"/>
        /// (imperative) and <see cref="HapbeatParameterBinding"/> Update (declarative)
        /// <b>both call this</b> so the formula lives in one place.
        /// Typical modulator range is [0, 1] (= 0..authored); above 1 boosts, up to the
        /// sent value's cap of 1.
        /// </summary>
        public void ApplyGainModulation(float modulator)
        {
            Gain = BaselineGain * modulator;  // Gain setter clamps the product to [0, 1].
        }

        /// <summary>
        /// Stereo pan, <c>−1</c> (full left) .. <c>+1</c> (full right).
        /// Mono sources are upmixed before this balance is applied. Thread-safe.
        /// </summary>
        public float Pan
        {
            get => Volatile.Read(ref _pan);
            set => Volatile.Write(ref _pan, Mathf.Clamp(FiniteOrZero(value), -1f, 1f));
        }

        /// <summary>Lowest <see cref="PlaybackRate"/> (a quarter speed).</summary>
        public const float MinPlaybackRate = 0.25f;
        /// <summary>Highest <see cref="PlaybackRate"/> (four times the speed).</summary>
        public const float MaxPlaybackRate = 4f;

        /// <summary>
        /// Playback rate (pitch) of this source, <see cref="MinPlaybackRate"/> (0.25) ..
        /// <see cref="MaxPlaybackRate"/> (4), default 1. Frequency and length change together:
        /// 2 plays an octave up in half the time, 0.5 an octave down in twice the time
        /// (contracts sdk-multi-stream.md §5.11). The mixer reads the clip at a fractional
        /// position that advances by this rate per output frame and interpolates linearly
        /// between neighbouring frames; at exactly 1 the output is unchanged. A change takes
        /// effect from the next 10 ms mix block, and the read position carries on (no jump).
        /// Values outside the range are clamped; NaN / infinity is written as 1. Thread-safe.
        /// </summary>
        public float PlaybackRate
        {
            get => Volatile.Read(ref _playbackRate);
            set => Volatile.Write(ref _playbackRate, ClampPlaybackRate(value));
        }

        /// <summary>Clamps <paramref name="rate"/> to 0.25..4; a non-finite value is 1.</summary>
        public static float ClampPlaybackRate(float rate) =>
            float.IsNaN(rate) || float.IsInfinity(rate) ? 1f : Mathf.Clamp(rate, MinPlaybackRate, MaxPlaybackRate);

        /// <summary>
        /// Whether this logical source repeats after its final frame. Thread-safe;
        /// changes apply to every existing endpoint cursor and to endpoints that
        /// resolve later. Setting this after the playback has stopped cannot revive it.
        /// </summary>
        public bool Loop
        {
            get => Volatile.Read(ref _loop) != 0;
            set => Volatile.Write(ref _loop, value ? 1 : 0);
        }

        /// <summary>True once <see cref="Stop"/> has been called (or the clip
        /// has finished playing on its own for non-loop entries).</summary>
        public bool IsStopped => Volatile.Read(ref _stopped) != 0;

        /// <summary>Whether this source is deferred, active on a transport endpoint, or stopped.</summary>
        public HapbeatStreamPlaybackStatus Status => (HapbeatStreamPlaybackStatus)Volatile.Read(ref _status);

        /// <summary>Machine-readable reason when <see cref="Status"/> is Deferred.</summary>
        public HapbeatStreamPlaybackDeferReason DeferReason =>
            (HapbeatStreamPlaybackDeferReason)Volatile.Read(ref _deferReason);

        /// <summary>True only after a matching transport endpoint has begun.</summary>
        public bool IsActive => Status == HapbeatStreamPlaybackStatus.Active;

        /// <summary>
        /// Request the stream to stop. The streaming scheduler checks this
        /// between chunks and sends <c>STREAM_END</c> shortly after. Safe to
        /// call from any thread.
        /// </summary>
        public void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
            Volatile.Write(ref _status, (int)HapbeatStreamPlaybackStatus.Stopped);
            Volatile.Write(ref _deferReason, (int)HapbeatStreamPlaybackDeferReason.None);
            Interlocked.Exchange(ref _onStopRequested, null)?.Invoke();
        }

        /// <summary>Internal: mark the stream as finished after the scheduler removes it.</summary>
        internal void MarkStopped()
        {
            Volatile.Write(ref _stopped, 1);
            Volatile.Write(ref _status, (int)HapbeatStreamPlaybackStatus.Stopped);
            Volatile.Write(ref _deferReason, (int)HapbeatStreamPlaybackDeferReason.None);
            Interlocked.Exchange(ref _onStopRequested, null);
        }

        internal void MarkActive()
        {
            if (IsStopped) return;
            Volatile.Write(ref _deferReason, (int)HapbeatStreamPlaybackDeferReason.None);
            Volatile.Write(ref _status, (int)HapbeatStreamPlaybackStatus.Active);
        }

        internal void MarkDeferred(HapbeatStreamPlaybackDeferReason reason)
        {
            if (IsStopped) return;
            Volatile.Write(ref _deferReason, (int)reason);
            Volatile.Write(ref _status, (int)HapbeatStreamPlaybackStatus.Deferred);
        }

        /// <summary>
        /// Stereo-balance per-channel gain coefficients derived from
        /// <see cref="Pan"/>. Returns <c>(gainL, gainR)</c>. For mono paths,
        /// the caller should just use the overall <see cref="Gain"/>.
        ///
        /// <para><b>Linear balance, not equal-power</b>:
        /// <list type="bullet">
        ///   <item><c>pan = 0</c> (default): <c>gainL = gainR = 1.0</c> — passthrough.
        ///         A stereo clip plays at the same per-channel amplitude as an
        ///         equivalent mono clip; no hidden attenuation by √½.</item>
        ///   <item><c>pan = −1</c>: <c>gainL = 1.0, gainR = 0</c> — full left.</item>
        ///   <item><c>pan = +1</c>: <c>gainL = 0, gainR = 1.0</c> — full right.</item>
        /// </list>
        /// Audio mixers favour equal-power because binaural summation in one ear
        /// would otherwise add up. Hapbeat's left / right actuators are
        /// physically separate on the body — they don't sum into a single
        /// perception — so equal-power's compensation only hurts, attenuating
        /// every centered clip by ~3 dB relative to the mono equivalent.
        /// </para>
        /// </summary>
        internal void GetStereoChannelGains(out float gainL, out float gainR)
        {
            float pan = Volatile.Read(ref _pan);
            gainL = pan <= 0f ? 1f : 1f - pan;
            gainR = pan >= 0f ? 1f : 1f + pan;
        }
    }
}
