namespace Hapbeat
{
    /// <summary>
    /// The value the SDK sends for a haptic's strength (contracts kit-format.md
    /// "強さの式（正本）"):
    /// <code>
    /// output = clip × app_gain × device_volume
    /// clip   = WAV × clip_gain
    /// sent   = clip_gain × app_gain   (finite and ≥ 0, otherwise 0; no upper cap)
    /// </code>
    /// <c>clip_gain</c> is the clip's strength from the Kit manifest
    /// (<see cref="HapbeatEventEntry.EffectiveClipGain"/>, 1 when unknown); <c>app_gain</c>
    /// is the product of every multiplier the app applies (the entry's <c>gain</c>, the
    /// trigger multiplier, a binding output, a call-time <c>gain</c>). app_gain = 1 plays the
    /// clip as loud as the Kit (Studio) set it; above 1 plays louder. The product is not
    /// capped: the PLAY <c>gain</c> (<see cref="HapbeatProtocol.BuildPlayPayload"/>) and a
    /// stream source's PCM multiplier (<see cref="HapbeatStreamPlayback.Gain"/>) both pass
    /// through <see cref="ToSendGain(float)"/>, so the same entry at the same gain is as loud
    /// fired as streamed. What exceeds PCM16 saturates at the output (the device's output
    /// stage for a PLAY, the conversion to PCM16 for a stream).
    /// </summary>
    public static class HapbeatGain
    {
        /// <summary><c>clipGain × appGain</c>, no upper cap; NaN / infinity / negative is sent as 0.</summary>
        public static float ToSendGain(float clipGain, float appGain) => ToSendGain(clipGain * appGain);

        /// <summary>
        /// An already multiplied <c>clip_gain × app_gain</c> as it is sent: the value itself
        /// when it is finite and ≥ 0 (no upper cap), otherwise 0 (silence; e.g. a bound
        /// parameter divided by zero).
        /// </summary>
        public static float ToSendGain(float product) =>
            float.IsNaN(product) || float.IsInfinity(product) || product < 0f ? 0f : product;
    }
}
