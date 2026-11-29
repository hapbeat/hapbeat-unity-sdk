using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace Hapbeat
{
    /// <summary>
    /// Which StreamClips are installed on the device, for <see cref="HapbeatDeliveryMode.Fire"/>.
    /// <para>
    /// Read on first use from the TextAsset <c>Resources/HapbeatFireTable.json</c> (no asset =
    /// empty table, so every clip streams). Written by the Kit build tool, one per demo:
    /// <c>{"version":1,"kit":"fps-kit","clips":{"&lt;AudioClip.name&gt;":"fps-kit.&lt;basename&gt;"}}</c>.
    /// A malformed file or another version is ignored with a warning (empty table).
    /// </para>
    /// </summary>
    public static class HapbeatFireTable
    {
        /// <summary>Resources path of the table (without extension).</summary>
        public const string ResourcePath = "HapbeatFireTable";

        /// <summary>The table format this SDK reads.</summary>
        public const int SupportedVersion = 1;

        private static Dictionary<string, string> _clips;
        private static string _kit;

        /// <summary>
        /// The device event id that replaces <paramref name="clip"/> (looked up by
        /// <see cref="UnityEngine.Object.name"/>). False for a null clip or a clip not in the table.
        /// </summary>
        public static bool TryGetEventId(AudioClip clip, out string eventId)
        {
            eventId = null;
            if (clip == null) return false;
            EnsureLoaded();
            return _clips.TryGetValue(clip.name, out eventId) && !string.IsNullOrEmpty(eventId);
        }

        /// <summary>Number of clips in the table.</summary>
        public static int Count
        {
            get
            {
                EnsureLoaded();
                return _clips.Count;
            }
        }

        /// <summary>Kit name in the table, or null when there is none.</summary>
        internal static string Kit
        {
            get
            {
                EnsureLoaded();
                return _kit;
            }
        }

        /// <summary>
        /// Tests: use <paramref name="json"/> as if it were the Resources asset. Null returns
        /// to the not-loaded state, so the next use reads Resources again.
        /// </summary>
        internal static void SetForTests(string json)
        {
            if (json == null)
            {
                _clips = null;
                _kit = null;
                return;
            }
            Load(json, "test table");
        }

        private static void EnsureLoaded()
        {
            if (_clips != null) return;
            var asset = Resources.Load<TextAsset>(ResourcePath);
            if (asset == null)
            {
                _clips = new Dictionary<string, string>();
                _kit = null;
                return;
            }
            Load(asset.text, $"Resources/{ResourcePath}.json");
        }

        private static void Load(string json, string source)
        {
            _clips = new Dictionary<string, string>();
            _kit = null;
            if (!TryParse(json, out int version, out string kit, out Dictionary<string, string> clips, out string error))
            {
                Debug.LogWarning($"[Hapbeat] {source} could not be read ({error}); every clip streams.");
                return;
            }
            if (version != SupportedVersion)
            {
                Debug.LogWarning($"[Hapbeat] {source} has version {version}; this SDK reads version " +
                                 $"{SupportedVersion}. Every clip streams.");
                return;
            }
            _clips = clips;
            _kit = kit;
        }

        /// <summary>
        /// Parse the table. Unknown top-level keys are skipped; <c>clips</c> values that are not
        /// strings make the whole table invalid. Pure, for tests.
        /// </summary>
        internal static bool TryParse(string json, out int version, out string kit,
            out Dictionary<string, string> clips, out string error)
        {
            version = 0;
            kit = null;
            clips = new Dictionary<string, string>();
            error = null;
            try
            {
                var reader = new JsonReader(json ?? "");
                if (!(reader.ReadValue() is Dictionary<string, object> root))
                {
                    error = "the top level is not an object";
                    return false;
                }
                reader.ExpectEnd();

                if (!root.TryGetValue("version", out object v) || !(v is double dv) || dv != Math.Floor(dv))
                {
                    error = "\"version\" is missing or not an integer";
                    return false;
                }
                version = (int)dv;

                if (root.TryGetValue("kit", out object k))
                {
                    if (k != null && !(k is string))
                    {
                        error = "\"kit\" is not a string";
                        return false;
                    }
                    kit = (string)k;
                }

                if (root.TryGetValue("clips", out object c))
                {
                    if (!(c is Dictionary<string, object> map))
                    {
                        error = "\"clips\" is not an object";
                        return false;
                    }
                    foreach (var pair in map)
                    {
                        if (!(pair.Value is string id))
                        {
                            error = $"\"clips\".\"{pair.Key}\" is not a string";
                            return false;
                        }
                        clips[pair.Key] = id;
                    }
                }
                return true;
            }
            catch (FormatException ex)
            {
                error = ex.Message;
                clips = new Dictionary<string, string>();
                return false;
            }
        }

        /// <summary>Minimal JSON reader (objects, arrays, strings, numbers, true/false/null).</summary>
        private sealed class JsonReader
        {
            private readonly string _s;
            private int _i;

            public JsonReader(string s)
            {
                _s = s;
            }

            public void ExpectEnd()
            {
                SkipWhitespace();
                if (_i != _s.Length) throw Error("unexpected text after the end");
            }

            public object ReadValue()
            {
                SkipWhitespace();
                if (_i >= _s.Length) throw Error("unexpected end");
                char ch = _s[_i];
                switch (ch)
                {
                    case '{': return ReadObject();
                    case '[': return ReadArray();
                    case '"': return ReadString();
                    case 't': ReadLiteral("true"); return true;
                    case 'f': ReadLiteral("false"); return false;
                    case 'n': ReadLiteral("null"); return null;
                    default:
                        if (ch == '-' || (ch >= '0' && ch <= '9')) return ReadNumber();
                        throw Error($"unexpected '{ch}'");
                }
            }

            private Dictionary<string, object> ReadObject()
            {
                var result = new Dictionary<string, object>();
                _i++; // {
                SkipWhitespace();
                if (Peek() == '}') { _i++; return result; }
                while (true)
                {
                    SkipWhitespace();
                    if (Peek() != '"') throw Error("expected a key");
                    string key = ReadString();
                    SkipWhitespace();
                    if (Peek() != ':') throw Error("expected ':'");
                    _i++;
                    result[key] = ReadValue();
                    SkipWhitespace();
                    char ch = Peek();
                    _i++;
                    if (ch == ',') continue;
                    if (ch == '}') return result;
                    throw Error("expected ',' or '}'");
                }
            }

            private List<object> ReadArray()
            {
                var result = new List<object>();
                _i++; // [
                SkipWhitespace();
                if (Peek() == ']') { _i++; return result; }
                while (true)
                {
                    result.Add(ReadValue());
                    SkipWhitespace();
                    char ch = Peek();
                    _i++;
                    if (ch == ',') continue;
                    if (ch == ']') return result;
                    throw Error("expected ',' or ']'");
                }
            }

            private string ReadString()
            {
                var sb = new StringBuilder();
                _i++; // opening quote
                while (true)
                {
                    if (_i >= _s.Length) throw Error("unterminated string");
                    char ch = _s[_i++];
                    if (ch == '"') return sb.ToString();
                    if (ch != '\\')
                    {
                        sb.Append(ch);
                        continue;
                    }
                    if (_i >= _s.Length) throw Error("unterminated escape");
                    char esc = _s[_i++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (_i + 4 > _s.Length ||
                                !int.TryParse(_s.Substring(_i, 4), NumberStyles.HexNumber,
                                    CultureInfo.InvariantCulture, out int code))
                                throw Error("bad \\u escape");
                            sb.Append((char)code);
                            _i += 4;
                            break;
                        default: throw Error($"bad escape '\\{esc}'");
                    }
                }
            }

            private double ReadNumber()
            {
                int start = _i;
                while (_i < _s.Length && "+-0123456789.eE".IndexOf(_s[_i]) >= 0) _i++;
                if (!double.TryParse(_s.Substring(start, _i - start), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double value))
                    throw Error("bad number");
                return value;
            }

            private void ReadLiteral(string literal)
            {
                if (string.CompareOrdinal(_s, _i, literal, 0, literal.Length) != 0) throw Error("bad literal");
                _i += literal.Length;
            }

            private char Peek() => _i < _s.Length ? _s[_i] : '\0';

            private void SkipWhitespace()
            {
                while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
            }

            private FormatException Error(string message) => new FormatException($"{message} at {_i}");
        }
    }
}
