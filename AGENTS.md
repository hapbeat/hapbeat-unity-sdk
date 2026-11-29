# Hapbeat Unity SDK — context for AI coding agents

Single self-contained reference so an AI coding agent can use this SDK correctly
from one file. Unity package id: `com.hapbeat.sdk`. C# namespace: `Hapbeat`.

- last-verified-against: package 1.0.1 (requires Unity `6000.0`+)
- Source of truth is the code: public runtime API in `Runtime/HapbeatManager.cs`,
  the EventMap model in `Runtime/HapbeatEventMap.cs` + `Runtime/HapbeatEventEntry.cs`,
  WifiUdp routing / addressing in `Runtime/HapbeatClient.cs`, settings in
  `Runtime/HapbeatConfig.cs`, sound / haptics timing in `Runtime/HapbeatAvSync.cs`. If this file
  disagrees with the code, the code wins.
- Canonical docs: https://devtools.hapbeat.com/docs/sdk-integration/unity-sdk/
- Event id and wire format are defined by **hapbeat-contracts** (e.g.
  `device-addressing.md`); follow it, do not redefine here.

## What it is

A Unity SDK to drive Hapbeat haptic devices over Wi-Fi UDP on the LAN. 2D / 3D /
XR (Quest, Pico, Vision Pro). No cloud. `PLAY` / `STOP` / `STOP_ALL` unicast to
PONG-known devices and fall back to broadcast when none are known. `StreamClip`
instead waits for matching PONG-resolved endpoints and sends each `STREAM_*` packet
only to those explicit endpoints; it never broadcasts target-less `STREAM_DATA`.
`PING` / `CONNECT_STATUS` stay broadcast for discovery. The device also self-filters
by target address; UDP has no ACK ("late is worse than dropped"). It does NOT author
or flash Kits (that's Hapbeat Studio) and is not a Bluetooth transport.

## Install & connect

Unity Package Manager → `+` → **Add package from git URL...**:
```
https://github.com/Hapbeat/hapbeat-unity-sdk.git
```
Then add the manager to your scene: `GameObject > Hapbeat > Event Router` (creates
a `[Hapbeat Event Router]` GameObject with a `HapbeatManager`). It auto-connects
(opens the UDP socket) on `Awake` — no manual `Connect()` needed in the common case.

## Make it vibrate (minimal)

```csharp
using Hapbeat;

HapbeatManager.Instance.Play("sample-kit.sine_100hz", gain: 0.3f);  // gain 0..2, default 1.0; sent value capped at 1
HapbeatManager.Instance.Play("sample-kit.sine_100hz", gain: 0.3f, pan: -1f);  // pan -1 left / 0 center / +1 right
HapbeatManager.Instance.Stop("sample-kit.sine_100hz");
HapbeatManager.Instance.StopAll();
```

`pan` on FIRE is expanded to per-channel gains by the device mixer and needs
**firmware with DEC-055 PLAY pan support**; older firmware ignores it and plays centered.

## Core model: trigger vs tuning, linked by event id

- **Trigger side** (when/where to fire): a Trigger component or a `Play(id)` call.
- **Tuning side** (what/how strong): the **EventMap** entry + the Kit's
  `parameters.clip_gain` (the clip's strength). Keep gains/targets out of firing code; put them in the
  EventMap (and the Studio-authored Kit), referenced only by **event id**.

Recommended path = an `HapbeatEventMap` ScriptableObject
(`Assets > Create > Hapbeat > Event Map`) + a Trigger component. Triggers reference
entries by a **stable GUID** (`HapbeatEventEntry.id`), so reordering entries never
breaks wiring. Direct `Play(id, gain)` bypasses the EventMap (gain hardcoded).

`HapbeatEventEntry` fields: `mode` (`HapticMode.Command` | `HapticMode.StreamClip`),
`displayName`, `category`, `eventName` (=> `eventId` is `category.eventName`, i.e.
`<kit-name>.<clip-name>`), `streamClip`, `loop`, `gain` (0..2), `target`,
`delayOffsetSeconds` (per-entry, added to this device's `HapbeatAvSync` offset by
Triggers), `notes`, `bindings`, `manifestOverride`. Strength model: output = clip × app_gain × device volume,
clip = WAV × `clip_gain`. `GetEffectiveGain()` = `clip_gain × gain` (clip_gain 1 when the Kit has none);
the trigger multiplier, binding output and a call-time `gain` multiply on top (they are all `app_gain`),
and only the final product is clamped: sent value = `clamp(clip_gain × app_gain, 0, 1)`. A direct
`Play(id, gain)` knows no `clip_gain` (1), so it sends `clamp(gain, 0, 1)`.

## Public runtime API (`HapbeatManager.Instance`, verbatim)

```csharp
public static HapbeatManager Instance { get; }

public void Play(string eventId, float gain = 1.0f, string displayName = null, string target = null, float pan = 0f)
public void PlayScheduled(string eventId, long targetTimeUs, float gain = 1.0f, string target = null, float pan = 0f)
public void Stop(string eventId, string displayName = null, string target = null)
public void StopAll(string target = null)
public void Ping()
public void Connect()
public void Disconnect()
public void Discover(int timeoutMs = 3000)
public void ReacquireStreamOwnership()   // explicit takeover after another app superseded this one

public HapbeatStreamPlayback StreamAudioClip(AudioClip clip, float gain = 1.0f, string target = null, bool loop = false)
public HapbeatStreamPlayback StreamAudioClip(AudioClip clip, float baselineGain, float initialGain, string target, bool loop)
public HapbeatStreamPlayback StreamAudioClip(AudioClip clip, float baselineGain, float initialGain, string target, bool loop,
    double startDelaySeconds)   // starts that much later on the stream timeline (sample-accurate)
public void StopStream()
```
Useful state / events:
```csharp
public bool IsConnected { get; }   // socket open (stays true even if device is off)
public int  AliveDeviceCount { get; }   // devices that PONGed recently; HUD: "N connected"
public bool IsAlive { get; }
public bool IsStreaming { get; }
public HapbeatStreamPlayback ActivePlayback { get; }
public IReadOnlyList<HapbeatDevice> DiscoveredDevices { get; }
public string AppName { get; }     // before <p>/<g> placeholder substitution
public float  HapticDelaySeconds { get; }   // = HapbeatAvSync.HapticDelaySeconds (Triggers only)
public long   TimeOffsetUs { get; }
public event Action OnConnected, OnDisconnected;
public event Action<string> OnError;
public event Action<long> OnPong;  // round-trip time (us)
public static event Action<HapbeatFired> Fired;  // once per haptic fire, when the game fires (see below)
public IReadOnlyList<HapbeatStreamEndpointInfo> GetStreamEndpoints(); // per device: Ip, Address, StreamClass (Unknown/Gen1/Gen2), LeaseState (None/Valid/Unavailable/Superseded), CapsGeneration (-1 unknown, 0 none)
public event Action<HapbeatStreamEndpointInfo> OnStreamEndpointChanged; // a device's StreamClass or LeaseState changed
```
`HapbeatFired` fields: `string entryId` (Event Map entry id; null for a direct
`Play` / `StreamAudioClip` call), `string eventId`, `string displayName`,
`HapticMode mode`, `float gain` (the multiplier the game applied on top of the entry's
gain; for a direct call, the gain passed), `string target`, `bool loop`,
`HapbeatEventMap map`, `UnityEngine.Object sender` (the trigger / state behaviour, or
null), `int frame` (`Time.frameCount`), `double time` (`Time.timeAsDouble`).

`HapbeatStreamPlayback` (returned by `StreamAudioClip`) — write per frame to
modulate one source: `string Id { get; }`, `float Gain { get; set; }`,
`float Pan { get; set; }`, `bool Loop { get; set; }`, `float BaselineGain { get; }`,
`void ApplyGainModulation(float)`, `HapbeatStreamPlaybackStatus Status { get; }`
(`Deferred` / `Active` / `Stopped`), `HapbeatStreamPlaybackDeferReason DeferReason { get; }`
(`NoResolvedEndpoint`, `UnknownClass` = the device has not answered the lease request yet,
`LeaseUnavailable`, `Superseded` = another app streamed to it later; the first of
Superseded > LeaseUnavailable > UnknownClass > NoResolvedEndpoint over the matching devices),
`bool IsStopped { get; }`, `bool IsActive { get; }`, `void Stop()`.

## Sound / haptics timing (`HapbeatAvSync`, static, 1.0.0)

Audio output latency differs per device, so the correction is per device (saved in
`PlayerPrefs`), not in the project-wide `HapbeatConfig`.

```csharp
public static float OffsetMs { get; set; }        // this device's offset E, ms, -300..300; + = haptic later, - = the app's sound later. Setting saves it
public static float DefaultOffsetMs { get; set; } // used while this device has no saved offset (e.g. a per-model value)
public static bool  HasSavedOffset { get; }
public static void  ClearSavedOffset()
public static event Action<float> Changed;        // main thread, value in ms
public static float HapticDelaySeconds { get; }   // max(0, OffsetMs) / 1000 — what Triggers wait before sending
public static void  Split(double soundSyncMs, double hapticSyncMs,
    out double soundDelaySeconds, out double hapticDelaySeconds, bool includeOffset = true)
public const string PrefsKey = "Hapbeat.AvOffsetMs";
```

- Triggers apply the positive part of `OffsetMs` (plus the entry's `delayOffsetSeconds`,
  clamped at 0) by themselves. Direct `Play` / `StreamAudioClip` / `Stop` calls do not.
- A negative offset means the app's own sound must wait; the SDK never delays audio.
  An app that plays its own sound calls `Split` (the materials' sync points from the
  cue table + `OffsetMs`) and fires the sound with `AudioSource.PlayScheduled` after
  `soundDelaySeconds` and the haptic with `HapbeatUnityEventTrigger.FireAfter(hapticDelaySeconds)`.
- A StreamClip delayed by a Trigger (or by `startDelaySeconds` / `FireAfter`) is placed
  on the stream timeline, sample-accurate; Command waits in a coroutine.
- Editor: `Hapbeat > Open Settings` → **Sound / Haptics Offset** → `Offset (ms)` sets this
  machine's value in Play mode. Apps let the player match it by ear and body with an
  in-app slider (e.g. a pause menu).

## Fire delivery (`HapbeatDelivery` / `HapbeatFireTable`, static)

Play one-shot StreamClips from the device's Kit instead of streaming them (e.g. on
unreliable venue Wi-Fi). EventMaps and game code stay unchanged.

```csharp
public enum HapbeatDeliveryMode { Stream, Fire }
public static HapbeatDeliveryMode HapbeatDelivery.Mode { get; set; }    // default Stream; -HapbeatDeliveryFire starts in Fire
public static int   HapbeatDelivery.CommandRepeat { get; set; }         // sends per PLAY, same seq, 1..3, default 2
public static float HapbeatDelivery.CommandRepeatIntervalMs { get; set; } // default 12
public static bool  HapbeatFireTable.TryGetEventId(AudioClip clip, out string eventId)
public static int   HapbeatFireTable.Count { get; }
```

- In Fire, a `StreamAudioClip` start (every overload, every trigger) with `loop == false`
  whose clip is in `Resources/HapbeatFireTable.json`
  (`{"version":1,"kit":"fps-kit","clips":{"<AudioClip.name>":"fps-kit.<basename>"}}`)
  is sent as PLAY of that event id. Loops and unlisted clips stream as before.
- PLAY gain = the gain the stream would start with (`HapbeatGain.ToSendGain`: ≥ 0, no upper cap),
  so a fired clip plays as loud as the stream; target and pan kept.
- Returns an already-stopped handle (not null): later Gain / Pan / Loop writes do nothing,
  so clips whose strength changes while playing must stay out of the table.
- The device needs the demo's Kit installed and plays at most 2 one-shots at once.

## Address Override (0.3.0) — one build, many headsets

Ship one build to N HMDs and let each send to its own Hapbeat. When an axis is
overridden, **every** send (Play / Stop / StopAll / StreamBegin) has its target
rewritten to that player / group, regardless of the EventMap entry's `target`.

```csharp
public const int AddressOverrideDisabled = -1;   // "leave this axis as the EventMap target says"

public void SetAddressOverride(int player, int group, bool persist = false)
public int  OverridePlayer { get; }
public int  OverrideGroup  { get; }
public void ClearPersistedAddressOverride()
public static bool TryGetPersistedAddressOverride(out int player, out int group)
public static int  ResolveEffectiveOverride(int configValue, int perDeviceValue)  // pure
public static string ApplyAddressPlaceholders(string appName, int overridePlayer, int overrideGroup)

// build-wide pinning (mirrors HapbeatConfig), read-only at runtime
public int  BuildOverridePlayer { get; }
public int  BuildOverrideGroup  { get; }
public bool IsPlayerForcedByBuild { get; }
public bool IsGroupForcedByBuild  { get; }

public const string PlayerPrefsKeyOverridePlayer = "Hapbeat.OverridePlayer";
public const string PlayerPrefsKeyOverrideGroup  = "Hapbeat.OverrideGroup";
```

- Valid numbers are `1..99`; anything else normalizes to `-1` (disabled).
- `persist: true` writes to `PlayerPrefs` (per-device state — never to the shared
  `HapbeatConfig` asset) and is restored on next launch.
- Precedence, per axis: `HapbeatConfig.buildOverride*` is `1-99` → forced (the panel /
  `SetAddressOverride` / `PlayerPrefs` are ignored, and nothing is written to
  `PlayerPrefs` for that axis) → else the persisted per-device value → else disabled.
- `appName` may contain `<p>` / `<g>`; they are replaced with the current override
  numbers (`-` when disabled) before sending, so the device OLED shows the pairing.
- `HapbeatClient.ResolveTarget(string target, int overridePlayer, int overrideGroup)`
  (static, no UnityEngine dependency) performs the target-string rewrite;
  `HapbeatClient.AddressMatches(string target, string deviceAddress)` mirrors the
  firmware's matching semantics; `HapbeatClient.NormalizeOverride(int)` does the
  1..99 / -1 normalization.
- `HapbeatAddressOverridePanel` (Runtime component, `Add Component >
  Hapbeat/Hapbeat Address Override Panel`) is a drop-in settings UI —
  `ScreenSpaceOverlay` or `WorldSpace` (VR, lazy-follow). Player -/+, Group -/+,
  Play, Apply, Exit. Public: `PlayerUp` / `PlayerDown` / `GroupUp` / `GroupDown` /
  `Apply`, `RegisterFocusable(Vector2Int, Button)`, `MoveFocus(Vector2Int)`,
  `ActivateFocused()`, `ShowFocusHighlight()`, `SnapToView()`, `PanelCanvasTransform`,
  `IsFollowingView`, `FollowVerticalOffset`, events `OnPlayRequested` / `OnExitRequested`.
- Editor: `Hapbeat > Open Runtime Status` shows saved / runtime / build-forced values.

## Trigger components (Inspector-only, no code)

Add via `Add Component > Hapbeat/...`. All reference an `HapbeatEventMap` + an entry:
- **Hapbeat Collision Trigger** (`HapbeatCollisionTrigger`) — physics On/TriggerEnter,
  2D/3D auto-detected; supports velocity-scaled gain. Attach to the colliding GO.
- **Hapbeat UnityEvent Trigger** (`HapbeatUnityEventTrigger`) — exposes
  `public void Fire()`, `public void FireAfter(float delaySeconds)` (the caller's own
  haptic delay instead of this device's offset, e.g. from `HapbeatAvSync.Split`),
  `public void FireWithGain(float gain)` (the call-time `gain` multiplies the entry's
  `clip_gain × gain` and the trigger multiplier; it never replaces them), `public void Stop()`.
  Wire `Fire()` to UI Button `OnClick`, XR Interaction Toolkit events, Animation
  Events, or any UnityEvent.
- **Hapbeat Sequence Trigger** (`HapbeatSequenceTrigger`) — grab/hold/release phases.
- **Hapbeat Tick Trigger** (`HapbeatTickEmitter`) — snap/detent haptics from a
  continuous value (Slider / ScrollRect); `AbsolutePosition` or `AccumulatedMotion`.
- **Hapbeat Parameter Binding** (`HapbeatParameterBinding`) — maps a Transform/value
  to `StreamGain` / `StreamPan` on an active StreamClip playback in real time.
- **Hapbeat Action Helper** (`HapbeatActionHelper`) — instance-method wrappers for
  `Stop` / `StopAll` / `StopStream` / `Ping`, so singleton calls can be wired from
  Inspector UnityEvents.
- **Hapbeat Key Dispatcher** (`HapbeatKeyDispatcher`) — key → UnityEvent (Input System).
- **Hapbeat Status Overlay** (`HapbeatStatusOverlay`) — connection / RTT debug HUD.
- `HapbeatStateBehaviour` — a `StateMachineBehaviour`, **not** a component: select an
  Animator state → Add Behaviour. Separate entries for state Enter / Exit, optional
  `Required Previous State`, looping StreamClip auto-stops on state exit. (The
  pre-0.2.0 `HapbeatAnimatorTrigger` no longer exists.)

## Recording for Hapbeat Studio's Scene (`HapbeatManager.Fired`)

`HapbeatManager.Fired` is raised once per haptic fire — every trigger above,
`HapbeatStateBehaviour`, and direct `Play` / `StreamAudioClip` calls — at the moment
the game fires (after cooldown / enable checks, before any entry delay, `FireAfter`
or sequence start delay), so a scene can be recorded without changing game code, even
when the triggers are wired only in the Inspector. Not raised for stops.
- Subscribe in a recorder script (`HapbeatManager.Fired += OnFired;`, unsubscribe in
  `OnDisable` — it is a static event) and, for each fire with an `entryId`, write one
  contracts `scene-recording.md` §5 line to the log with the marker `HAPBEAT_SCENE `:
  `Debug.Log("HAPBEAT_SCENE " + json)` with
  `{"t":"cue","frame":<Time.frameCount − start frame>,"source":"unity:<map guid>/<entryId>","gain":…}`,
  where `<map guid>` is the asset guid of `fired.map` (Editor: `AssetDatabase.TryGetGUIDAndLocalFileIdentifier`;
  a duplicated Event Map keeps its entries' ids, so the guid tells them apart).
  The project's `hapbeat-scene.json` `bindings` maps each source to a cue.
  A direct call (`entryId == null`) has no `source`; write a `cue` yourself if needed.
  `Fired` reports a loop's start only: write its input (`level`) from your recorder.
- Record with No Network (`HapbeatConfig.noNetwork` or the `-HapbeatNoNetwork`
  command-line flag): `Fired` is still raised, nothing is sent to devices.
- Steps and a ready-made recorder: `hapbeat-helper scene guide --engine unity` and
  `hapbeat-helper scene template unity`.

## Configuration (`HapbeatConfig`, `Assets > Create > Hapbeat > Config`)

`port` (UDP, default `7700`) · `appName` (max 16 chars, shown on the device OLED;
empty = `Application.productName`; supports `<p>` / `<g>`) · `buildOverridePlayer` /
`buildOverrideGroup` (default `-1`, clamped to `-1..99`; `1-99` pins that axis for the
whole build) · `autoReconnect` (default `true`; exponential backoff 2 s → 30 s) ·
`pingInterval` (5 s) · `streamSendAheadSeconds` (0.05) · `commandUnicast` (default
`true`) · `enableLogging` / `verboseLogging`. Settings window: `Hapbeat > Open Settings`.
The sound / haptics offset is not here; it is per device (`HapbeatAvSync`, above).

## Command vs StreamClip (same EventMap, branches on `mode`)

| `HapticMode` | what happens | pre-deploy |
|---|---|---|
| `Command` | SDK sends PLAY by `eventId`; device plays its installed clip | yes (flash Kit in Studio) |
| `StreamClip` | SDK reads the `streamClip` AudioClip and streams PCM16 over UDP | no |

Rule of thumb: prototype with StreamClip, ship with Command.

## Targeting (device-addressing)

`target` strings: `player_1/pos_chest` (one), `*/pos_neck` (all neck), `group_<N>`
suffix, `""`/`null` = broadcast. Standard positions live in
`HapbeatEventEntry.StandardPositions` (`pos_neck`, `pos_chest`, `pos_abd`, …); build
one with `HapbeatEventEntry.BuildTarget(int player, string position)`. Device
addresses are always the canonical `player_<N>/<position>/group_<M>` and default to
`player_1` / `group_1` — number your demo groups from 2 up so an unconfigured device
is obvious. Address Override (above) rewrites the player / group slots of whatever
target the EventMap supplies.

## Gotchas

- Nothing buzzes but a device is online => the `eventId` is not in the deployed Kit
  (#1 cause), the `target` does not match (try `""`), or an Address Override is
  routing to a player/group no device is on. `Command` events need the Kit flashed
  in Studio; `StreamClip` works with no deploy.
- StreamClip accepts differing sample rates and mono/stereo clips; the SDK normalizes
  each source to 16 kHz stereo PCM16 and mixes matching sources per device endpoint.
  A source without a matching PONG-resolved endpoint returns a non-null playback in
  `Deferred` state and sends no stream packet until that endpoint is discovered.
- An endpoint session stays armed for at least 300 ms after its last source leaves.
  A source added during that linger joins the same session without another BEGIN.
  Only for Stream Gen 1 devices (firmware below 0.5.0), a new BEGIN after END to the
  same endpoint is delayed by at least 300 ms; Stream Gen 2 devices restart immediately.
- Streams use Stream Gen 2 (session stream: lease + generation) on firmware 0.5.0+ and
  fall back per device to Stream Gen 1 on older firmware. Firmware 0.5.0+ needs this
  SDK 0.6.0+ for streams (FIRE/PLAY work with any version).
- The first StreamClip to a device waits one round trip (`Deferred`, `UnknownClass`):
  the SDK asks for a stream lease by unicast only from the devices a Playback targets,
  and keeps it for 15 s after the last stream.
- Stream ownership: if another application starts streaming to the same device, this
  app's lease is superseded and its streams stay deferred (a warning is logged). The
  SDK never takes the device back on its own except when the app regains focus; call
  `HapbeatManager.Instance.ReacquireStreamOwnership()` from an explicit user action.
  In the Editor, a StreamClip Test Play reacquires automatically. Active sources
  continue from their current position after a reacquisition.
- Stream leases are refreshed by their own unicast PINGs every 5 s, independent of
  `pingInterval` (which only paces the discovery broadcast and CONNECT_STATUS).
- If a device's STOP_ALL ends a stream (from any app), the Playbacks playing there leave
  that device for good (they keep playing on other devices); start a new `StreamAudioClip`
  to play there again.
- `IsConnected` only means the socket is open; use `AliveDeviceCount` / `OnPong` to
  know a device actually answered. StreamClip requires a matching PONG; one-shot
  commands can still use their broadcast fallback.
- Multi-homed PC: the one-shot command broadcast fallback may exit the wrong NIC —
  ensure the Hapbeat LAN's NIC has the route.
- Edit-mode test: the `HapbeatManager` Inspector has Connect / Discover / Play / Stop
  buttons (no Play mode needed). `Hapbeat > Open Event Map` lists all entries + where
  each trigger is attached; `Hapbeat > Open Runtime Status` shows the addressing state.
- Upgrading the package: delete the old `Assets/Samples/Hapbeat SDK/<old version>/`
  folder before re-importing samples (UPM does not remove it, and duplicate classes
  break compilation). `Hapbeat > Diagnostics/Check Sample Versions` detects this.

## Editor menus (top-level `Hapbeat`)

`Open Event Map` · `Open Batch Setup` · `Open Settings` · `Open Runtime Status` ·
`Create Event Router` · `Create Event Map` · `Create HapbeatSDK Folder` ·
`Initial Scene Setup` · `Samples/Augment XRI Hand Demo` (and
`Samples/Augment XRI Hand Demo (+ diagnostic Event Logger)`) ·
`Export Event Map (Selected)` / `Export Event Map (All in Project)` ·
`Normalize Audio Folder (16kHz · 2ch · PCM16)` · `Attach Event Logger to Selected` /
`Remove Event Logger Wiring from Selected` · `Logs/Start Recording` (+ Stop / Reveal
Current File / Open Logs Folder / Dump Last Recording to Console) ·
`Disable Verbose Log on All Hapbeat Components` · `Close Edit-mode Transport` ·
`Diagnostics/Check Sample Versions`. Also `GameObject > Hapbeat > Event Router`.

## More detail

When this single file is not enough, an agent can fetch:

- **Complete reference in one text file (recommended next step):** https://devtools.hapbeat.com/_llms-txt/unity-sdk.txt
- **Samples in this package** (import via Package Manager): `BasicExample`,
  `Showcase`, `XR Helpers`, `XRI Hand Demo (haptics add-on)`, `VR Config Example`
- **Concepts** (shared by every SDK): event id <-> kit https://devtools.hapbeat.com/docs/concepts/event-id-and-kit/ - command vs clip https://devtools.hapbeat.com/docs/concepts/fire-vs-clip/ - targeting https://devtools.hapbeat.com/docs/concepts/group-player-addressing/ - communication model https://devtools.hapbeat.com/docs/concepts/communication-model/
- Human docs: https://devtools.hapbeat.com/docs/sdk-integration/unity-sdk/ - Portal: https://devtools.hapbeat.com/
