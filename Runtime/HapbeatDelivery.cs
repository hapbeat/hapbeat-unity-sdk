using UnityEngine;

namespace Hapbeat
{
    /// <summary>How a one-shot StreamClip reaches the device. See <see cref="HapbeatDelivery"/>.</summary>
    public enum HapbeatDeliveryMode
    {
        /// <summary>Every StreamClip streams its PCM (default).</summary>
        Stream,

        /// <summary>
        /// A non-looping StreamClip listed in <see cref="HapbeatFireTable"/> is sent as a
        /// PLAY of the matching event in the device's Kit instead of being streamed.
        /// Loops and unlisted clips still stream.
        /// </summary>
        Fire,
    }

    /// <summary>
    /// Runtime switch between streaming StreamClips and firing clips stored on the device.
    /// <para>
    /// In <see cref="HapbeatDeliveryMode.Fire"/>, every StreamClip start
    /// (<see cref="HapbeatManager.StreamAudioClip(AudioClip, float, string, bool)"/> and its
    /// overloads, and every trigger) with <c>loop == false</c> whose clip is in
    /// <see cref="HapbeatFireTable"/> is sent as a PLAY of that clip's event id, so the clip
    /// must be installed on the device as a Kit. The PLAY carries the gain the stream would
    /// have started with (not capped at 1), the target and the pan. The returned handle is
    /// already stopped: gain / pan / loop written to it later change nothing, so a clip whose
    /// strength changes while it plays must stay out of the table.
    /// </para>
    /// </summary>
    public static class HapbeatDelivery
    {
        /// <summary>Command-line argument that starts the process in <see cref="HapbeatDeliveryMode.Fire"/>.</summary>
        public const string FireCommandLineFlag = "-HapbeatDeliveryFire";

        /// <summary>Default for <see cref="CommandRepeat"/>.</summary>
        public const int DefaultCommandRepeat = 2;

        /// <summary>Lower bound for <see cref="CommandRepeat"/>.</summary>
        public const int MinCommandRepeat = 1;

        /// <summary>Upper bound for <see cref="CommandRepeat"/>.</summary>
        public const int MaxCommandRepeat = 3;

        /// <summary>Default for <see cref="CommandRepeatIntervalMs"/>.</summary>
        public const float DefaultCommandRepeatIntervalMs = 12f;

        private static int _mode = -1; // -1 = not decided yet (the command line is read on first use)
        private static int _commandRepeat = DefaultCommandRepeat;
        private static float _commandRepeatIntervalMs = DefaultCommandRepeatIntervalMs;

        /// <summary>
        /// Current delivery mode. <see cref="HapbeatDeliveryMode.Stream"/> by default, or
        /// <see cref="HapbeatDeliveryMode.Fire"/> when the process was started with
        /// <see cref="FireCommandLineFlag"/>. A change applies from the next StreamClip start.
        /// </summary>
        public static HapbeatDeliveryMode Mode
        {
            get
            {
                if (_mode < 0)
                {
                    string[] args;
                    try { args = System.Environment.GetCommandLineArgs(); }
                    catch { args = null; }
                    _mode = (int)(HasFireFlag(args) ? HapbeatDeliveryMode.Fire : HapbeatDeliveryMode.Stream);
                }
                return (HapbeatDeliveryMode)_mode;
            }
            set => _mode = (int)value;
        }

        /// <summary>
        /// How many times a Fire-delivery PLAY is sent, every time with the same sequence
        /// number (the device drops the duplicates: contracts message-format.md §7.1).
        /// Clamped to <see cref="MinCommandRepeat"/>..<see cref="MaxCommandRepeat"/>; default 2.
        /// </summary>
        public static int CommandRepeat
        {
            get => _commandRepeat;
            set => _commandRepeat = Mathf.Clamp(value, MinCommandRepeat, MaxCommandRepeat);
        }

        /// <summary>Interval between the sends of <see cref="CommandRepeat"/> (ms, default 12, at least 0).</summary>
        public static float CommandRepeatIntervalMs
        {
            get => _commandRepeatIntervalMs;
            set => _commandRepeatIntervalMs = float.IsNaN(value) || float.IsInfinity(value)
                ? DefaultCommandRepeatIntervalMs
                : Mathf.Max(0f, value);
        }

        /// <summary>Whether <paramref name="args"/> contains <see cref="FireCommandLineFlag"/>
        /// (case-insensitive). Pure, for tests.</summary>
        internal static bool HasFireFlag(string[] args)
        {
            if (args == null) return false;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], FireCommandLineFlag, System.StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>Tests: back to the defaults (the command line is read again on next use).</summary>
        internal static void ResetForTests()
        {
            _mode = -1;
            _commandRepeat = DefaultCommandRepeat;
            _commandRepeatIntervalMs = DefaultCommandRepeatIntervalMs;
        }
    }
}
