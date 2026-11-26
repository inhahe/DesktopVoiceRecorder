# Voice Recorder (Windows) — design

Internal design notes. `README.md` is the user-facing document; this file records how the pieces
fit together and why. Keep both current when features change. The Android app this one mirrors
(`../mobile voice recorder`) has its own `design.md`; where the two share a rule, the reasoning is
repeated here only as far as Windows changes it.

## Component map

```
MainWindow ──binds──> MainViewModel ──owns──> Recorder ──owns──> CaptureEngine (one per take)
  │                     │   │                    │                 ├─> Gain, LevelMeter, SpectrumAnalyzer
  │                     │   │                    │                 └─> IPcmEncoder (Wav | OggOpus | MediaFoundation)
  │                     │   │                    └─> IAudioBackend (WasapiBackend) ──> ICaptureStream (one per open)
  │                     │   ├─> SetupViewModel      (the next-recording panel)
  │                     │   └─> RecordingsViewModel (the recordings list, FileSystemWatcher)
  ├─ SpectrumView / LevelMeterView  (pull from an IMeterSource every frame: the Recorder, or the player's PlaybackMeters)
  ├─ TrayIcon, GlobalHotkeys  (MainWindow.Tray.cs: the notification area and system-wide shortcuts)
  │  RecordingsViewModel ──owns──> PlayerViewModel ──> AudioPlayer (WasapiPlayer + PlaybackFeed + reader)
  ├─ SettingsWindow ──> SettingsViewModel (working copy, applied on OK)
  └─ FirstRunWindow, TextPromptWindow, AboutWindow
                     all persisted state ──> AppSettings (SettingsStore: JSON)
```

- **Two projects.** `VoiceRecorder.Core` holds everything that isn't UI and is what the tests
  exercise; `VoiceRecorder` (WPF) only presents it. Pure rules (`InputDevices`, `FileNaming`,
  `FormatCapabilities`, `Gain`, the analyzer) have no Windows dependencies at all.
- **The Recorder is the service.** It plays the part of the Android app's `RecordingService`: it
  owns the take, the input rules and the end of a take. There is no separate process or service:
  closing the window asks before stopping, and Windows logging off stops and saves.
- **Settings is the only persistence.** `AppSettings` is plain data in
  `%APPDATA%\VoiceRecorder\settings.json`, saved through a temporary file and a move so a crash
  mid-save leaves the old file. Getters that feed the recorder normalise (`DefaultSpec`,
  `NextRecordingSpec`, `ClampedGainDb`), so a hand-edited or old file can't reach it out of range.

## Threads

| Thread | Does | Talks to the rest by |
|---|---|---|
| UI (STA) | Everything in `Recorder` and the view models | — |
| `wasapi-capture` (one per open stream, MTA) | Waits on WASAPI's event, copies each packet out | `ICaptureSink.OnAudio` → the engine's queue |
| `capture-processing` (one per engine, MTA) | Starts the encoder; gain, clip count, meters, encode; ends the take | Volatile counters; failures posted to the UI |
| `finish-take` (per stop) | Waits for the engine to drain and finalise | Posts the `StopReport` to the UI |
| Thread pool | Device enumeration and probes, notification callbacks, recording lengths, free-space queries, folder listings, opening and closing a recording for the player | `InputsChanged`, posted to the UI; awaited results |
| Player output (NAudio's, while playing) | Reads and decodes the recording, applies a seek handed over by the UI, feeds WASAPI and queues each block for the playback meters | `Stopped`, posted to the UI |

- **The Recorder is single-threaded by contract.** Every public member runs on the UI thread, and
  everything from elsewhere arrives through the `post` delegate (`Dispatcher.BeginInvoke`) before it
  touches state. So no state in `Recorder` is locked. Tests pass a queue they pump themselves.
- **Nothing that can block on a drive runs on the UI thread by itself.** Every file-system call
  can stall for the OS's timeout (tens of seconds) when the folder is on a network share that has
  dropped. The recorder's low-disk check is a periodic poll: it queries on its timer's thread, posts
  only the decision, and skips a tick while the last query is still blocked. A stopped take's size
  is read on the thread that finished it and comes in the `StopReport`. Everything the window asks
  for goes through `BackgroundQuery`: the storage estimate, the recordings list, the live take's
  size, and the name preview's lookup of the `_2`, `_3` suffix (on every keystroke; it shows the
  bare name until the answer is back). It runs one query at a time and, of the requests made
  meanwhile, only the latest: a stuck share holds one pool thread, not one per keystroke. Each
  request names its question (the name, the folder, the file); an answer is dropped only if a
  different question was asked meanwhile, so what is shown never answers an old one, while a poll
  slower than its interval still shows each answer (and runs once more after it). A query that
  fails is logged; applying the answer is the window's own code, so a failure there goes to the
  app's handler for UI errors instead, and neither stops later queries. No
  command's `CanExecute` touches a drive, since WPF re-evaluates those on every input event. What
  the user starts runs off the UI thread too, each with its own await: Record (see *Recording start
  flow*), choosing a folder (the test write, while the window says it is checking), Open folder,
  opening and renaming a recording, and setting up the folder's watcher (one set up for a folder
  changed again meanwhile is thrown away; once one is live the folder is listed again, since a
  file that arrived between the first listing and the watcher is in neither). Show in folder stays
  on the UI thread: it only starts Explorer with the path, which touches no drive here. Sending recordings to the Recycle Bin runs on
  an STA thread of its own (`StaThread`; the shell's file operation needs one), owned by the
  window for any question Windows asks, with the list disabled meanwhile.
- **Every encoder call happens on the processing thread.** Start, encode, finish and abort. Media
  Foundation's sink writer belongs to the apartment that created it and can't be marshalled out of
  it; started on the UI's STA thread and fed from the MTA processing thread, it failed its first
  `WriteSample` with E_NOINTERFACE. `RecorderApartmentTests` drives a take from an STA thread to
  keep it that way. The engine's constructor waits for the encoder to start and rethrows its error,
  so `StartRecording` still fails synchronously.
- **Capture threads never block on the disk.** They copy each packet into a pooled buffer and queue
  it; a slow disk or encoder only grows the queue. Gain is applied on the processing thread before
  the meters or the encoder see the samples, so all three describe the same signal.
- **COM objects live on MTA threads.** `WasapiBackend` creates its enumerator and notification
  client on the thread pool and each stream opens its device on its own thread, so no Core Audio
  call is marshalled through the UI thread's message loop.

## Recording start flow

1. **Record** (`MainViewModel.Record`): not while a new save folder is being checked (the take
   would go to the folder being replaced); the name must validate (`FileNaming.Validate`, which
   also refuses Windows' reserved names and a trailing dot); then the input gate: if the chosen
   input isn't attached, the "Input not connected" banner goes up instead (see *A missing input
   asks*). A refusal is said in the status line and, since Record may have come from a system-wide
   shortcut or the tray, through `Attention` too (a flash, or a notification while hidden).
2. `Begin` shows "Starting…" (`IsStarting`, Record disabled), freezes the panel (`Setup.Freeze`:
   nothing in it changes, and settings applied meanwhile wait, so the panel that locks into "This
   recording" describes what is being recorded; `Thaw` gives it back as it was, typed name
   included, if the take doesn't start) and does the parts that wait on the
   drive off the UI thread, since a save folder on a share that has dropped takes the OS's timeout
   (tens of seconds) to fail. It reserves the file: `FileNaming.ReserveUniqueFile` *creates* the
   first free `name.ext`, `name_2.ext`, … with `CreateNew`. Creating rather than checking is what
   makes "never overwrites" hold against a file appearing between the check and the open. Each
   start has its own completion and attempt number: one that failed clears "Starting…" before its
   dialog, so another can begin while it ends, and only the current one's end may clear it.
3. `Recorder.PrepareTake`, still off the UI thread, builds the engine, which starts the encoder on
   its own thread, opening the reserved file (unless the start was called off meanwhile: then
   only the reservation is removed). It touches none of the recorder's state (the one member that
   may run elsewhere; it starts the engine at unity gain, which StartRecording sets), and the
   engine leaves the shared meters alone, since monitoring may still be feeding them: an engine
   clears them at its end only if it was handed them (`ResetMeters`).
4. Back on the UI thread, `Recorder.StartRecording(PreparedTake)` resolves the input again, stops
   monitoring, queues the meters' reset on the new engine and opens the capture stream. Any
   failure, the input having gone meanwhile included, aborts the encoder and removes the
   reservation if it is still empty: the recorder does it itself, so no caller's error path can
   forget it and leave a zero-byte file in the list, and hands it to the pool (`discard`), since
   aborting the encoder waits on the drive. A take that is prepared but never started (the window
   was closed meanwhile) is disposed, which does the same.
5. Only once that succeeded is the typed base name remembered (`AppSettings.RememberBaseName`), and
   the panel locks into "This recording".

Closing the window during "Starting…" hides it, calls the start off (a take that gets prepared is
discarded rather than started, and no error is shown), and closes once it has settled, or after
15 s, or when asked to close again (the tray's Exit): a drive that never answers mustn't keep the
app from quitting.

The save folder changes only when idle (`SetFolderAsync` refuses during a take: Settings may have
been opened before a take started from the tray). Each change is numbered, and only the latest
one's check applies and clears "Checking…", whose status message it removes only if it still shows.
Settings compares the folder it returns with the one it opened with, so a folder whose check
passed while Settings was open isn't taken for a change back.

## The next-recording panel

The Android app asked for the name and per-recording format in a dialog before every take. On a
desktop the same choices sit in the window beside the recorder (`SetupViewModel`), so they are
visible while recording and between takes.

- **Sticky, with the defaults one click away.** The panel starts from the defaults and keeps what
  you set for further takes, which is what several takes in a row want, and for the next run.
  `AppSettings.NextRecording` holds its own choice, or null while it follows the defaults, so a
  panel left at them starts from them as they are next time, resolved for that run's encoders, not
  as a copy that goes stale. `StoreSpec` rewrites it whenever the spec or the defaults change,
  during a take too: a panel that was showing the defaults Settings changed then still follows
  them, though it moves only when the take ends, so a run cut short first doesn't bring the old
  ones back as its choice. The owner saves a second after the last change (`SpecStored`), at
  exit, and straight away for Settings and "Make these the defaults". On start it is read through
  `NextRecordingSpec`, made valid like the defaults; a format this machine can't record gives them.
  "Reset to defaults" and "Make these the defaults" appear only when it differs from them. A
  Settings change moves a panel that was still showing the old defaults, whether it was left that
  way in this run or the last; one you had changed keeps its choices, made valid again.
  The name works the same way: one the app chose (a timestamp, or the remembered name) starts again
  under the new settings, so turning name reuse off takes effect at once; one the user typed or
  picked from the ▾ list, its fresh timestamp included, is kept.
- **Locked while recording.** It then describes the take in progress ("This recording", "Recording
  to …") rather than the next one, and unlocks with the next starting name when the take ends. A
  Settings change made during the take waits until then (`OnSettingsChanged` while `IsLocked`), so
  the panel never shows a format other than the one being written.
- **One format picker, two places.** `FormatPickerViewModel` (with `FormatPickerView`) is the
  format, rate, bitrate-or-bit-depth and channel pickers over one spec, every change resolved
  through `FormatCapabilities.Resolve`. The panel and the Settings window's defaults both use it.
- **Lists before values.** When the spec changes, the rate and bitrate lists are raised before the
  selected values, because a ComboBox looks a new value up in its current list.
- **A timestamp name means "now".** While the name box holds a timestamp the app made and nobody
  has typed over (or the ▾ list's fresh entry), it is renewed when a take starts (`NameForTake`),
  when the window comes back to the front, and when the list opens. Otherwise a take started hours
  after the panel was reset would carry the reset's time. A typed or remembered name is kept as is.

## Filename model

As in the Android app: the *pattern* makes a fresh timestamp name; the *base name* is what was
typed or picked, and what the history remembers (`MergeRecent`, case-insensitive, newest first,
twelve kept); the *on-disk name* adds `_2`, `_3`, … until free. The pattern is a .NET custom
date/time format, which reads the Android app's `SimpleDateFormat` default identically. A
one-character pattern is escaped, since .NET would read it as a standard format ("d" =
"11/2/2026"). A pattern that makes an invalid name is refused in Settings and ignored if stored.

## Formats and what each accepts

`FormatCapabilities` is the set of whole `(rate, channels, bitrate)` combinations an encoder
accepts; rate and bitrate lists are derived from it. Combinations, not independent lists, because
Windows' WMA encoder offers each bitrate only at some rates and channel counts.
`FormatCapabilities.Resolve` snaps a wanted spec onto it (channels, then rate, then bitrate) and is
applied wherever a spec can enter a recording: a format change in the panel, the defaults in
Settings, and the defaults and the panel's last spec as loaded.

| Format | Written by | Accepted modes |
|---|---|---|
| WAV | `WavEncoder` | Every candidate rate (8–192 kHz), mono/stereo, 16- or 24-bit. The capture stream converts to any rate. |
| Opus | `OggOpusEncoder` (Concentus) | 8/12/16/24/48 kHz, the only rates Opus encodes; any offered bitrate. |
| M4A | `MediaFoundationEncoder` | Enumerated from Windows' AAC encoder, filtered. |
| WMA | `MediaFoundationEncoder` | Enumerated from Windows' WMA encoder, filtered. |

**The enumeration asks for usable encoders only**: `MFT_ENUM_FLAG_ALL` without `FIELDOFUSE`
(encoders that need an unlock this app never performs), sorted and filtered, as Microsoft's
transcoding samples do.

**The enumeration is filtered, because the encoders list more than a recorder should**
(`MediaFoundationTypes.IsOffered`). Windows 11's AAC encoder enumerates 279 types, among them ADTS
payloads (for `.aac` streams, not MP4), 6-channel ones, and HE-AAC and HE-AAC v2 at low bitrates.
Encoding every enumerated type and reading the file back (`Every_enumerated_mode_encodes`) showed
the HE-AAC files play through Windows' own decoder at half their rate, without the high band, and
HE-AAC v2 as mono. So M4A offers raw-payload AAC-LC only (profile levels 0x28–0x2B). The WMA
encoder also lists a quality-based VBR type whose nominal 16 bytes/s says nothing about its size;
WMA offers constant-bitrate types only. That test runs every offered mode, so a future encoder
whose claims don't hold fails it.

**The output type is the encoder's own.** `FindOutputType` re-enumerates at start and passes the
enumerated `IMFMediaType` to the sink writer as it comes: WMA types carry codec private data a
hand-built type would lack. Input is 16-bit PCM at the same rate and channels; neither encoder
resamples, which is why the capture stream delivers the recording's rate.

## Capture

`WasapiCaptureStream` opens the device in shared mode with `AUTOCONVERTPCM | SRC_DEFAULT_QUALITY`
and asks for 32-bit float at exactly the recording's rate and channel count. Windows' engine does
the resampling and channel mixing, so every device, whatever its own format, feeds the engine the
same thing, and a stream can be replaced mid-take (another input, a reconnect) without the encoder
noticing.

- **Processing modes** (`CaptureMode`): Standard opens with no client properties; Voice sets the
  Communications category (Windows then applies its communications-mode effects, such as echo
  cancellation and Voice Clarity, where the driver or OS has them); Raw sets
  `AUDCLNT_STREAMOPTIONS_RAW`, but only on a device whose property store declares raw support.
  Elsewhere it opens as Standard, and the stream's `ModeNote` says so, as it does when Exclusive
  falls back: the window shows that one note. A take
  keeps the mode it started with (`RequestedMode`).
- **Errors are sorted into three kinds** (`WasapiCaptureStream.Translate`): a lost device
  (invalidated, not found, the endpoint failing to be created because it went or changed during
  the open, the service restarting, or no data for 3 s) becomes
  `CaptureDeviceLostException`, which the recorder treats as the input going; E_ACCESSDENIED
  becomes `MicrophoneAccessDeniedException`; anything else ends the take as a capture failure.
- **Silent packets** (`AUDCLNT_BUFFERFLAGS_SILENT`) are delivered as zeros: their buffer contents
  are undefined.
- **Exclusive** (`CaptureMode.Exclusive`) opens the device for this app alone at the recording's
  rate (`OpenExclusive`), trying the recording's channel count and then the other, in 24-bit,
  32-bit integer (32 valid bits, and 24 valid bits in a 32-bit container, what most USB audio
  interfaces take; written out byte by byte, since NAudio's constructor makes any 32-bit
  extensible format float), 16-bit and 32-bit float layouts, plain and extensible formats both,
  since drivers recognise one or the other. The same layouts are probed for the device's native
  rates. It is polled every 10 ms rather than event driven: an event-driven exclusive
  buffer is a single device period (about 10 ms), which a busy moment overruns, while a polled one
  holds 200 ms like the shared stream's. What is waiting is read from the client's padding:
  `GetNextPacketSize` works for shared streams only. A layout the driver accepts when asked and
  refuses when opened is passed over for the next, on a new client. A buffer the driver wants aligned to its period is sized
  again from what it reports, on a new client. The device's integer samples are converted, and its
  channels mapped to the recording's, on the capture thread (`SampleConvert.FromPcm`), so the
  engine gets the same float stream as from shared mode. It isn't taken when another process has
  an active capture session on the device (Windows gives exclusive streams priority and would cut
  that one off), nor when the hardware doesn't run at the rate or Windows refuses exclusive use;
  then the stream opens shared, `EffectiveMode` is Standard and `ModeNote` says why, which the
  window shows. The panel's rate advice knows a rate captured natively (`CapturedNatively`): no
  upsampling or resampling warning for it.

## Input device selection

- **Persist the endpoint ID and the name.** `InputSelection` keeps both. `InputDevices.Match`
  tries the exact endpoint, then the same friendly name: the same USB device on another port gets a
  new endpoint ID. It never matches a different device; the Android app's "any device of the same
  type" fallback is not carried over, since on a PC with two USB mics it would swap one for the other.
- **Automatic follows Windows' default.** `Effective` gives the default device for Automatic, the
  matched one otherwise. Under Automatic, the recorder moves capture to a new default as soon as
  Windows changes it (the Android app's "whatever the platform picks"), and pauses only when there
  is no capture device at all.
- **The device list is a snapshot.** `WasapiBackend` rebuilds it on the thread pool 150 ms after
  the last of a burst of notifications (added, removed, state, default, property — the last covers a
  new Default Format in Sound settings), and only announces a list that differs. Reading `Inputs`
  costs nothing, which matters because the UI reads it on every refresh.
- **Each device is probed once per format.** Besides the mix format, `ProbeNative` asks the driver
  which rates and channel counts it accepts in exclusive mode (`IsFormatSupported` only asks; it
  opens nothing), cached per endpoint and mix format. That is where "this mic is mono" and "its
  hardware can run at 96 kHz" come from.

### A missing input asks; it never falls back

The Android app's rule, applied the same way: a chosen input that isn't attached stops and asks at
every point where a recording can begin or carry on.

- **Windows doesn't re-route a stream opened on a device**; when the device goes, the stream dies
  with AUDCLNT_E_DEVICE_INVALIDATED. So the danger isn't a silent switch, but deciding what happens
  next, and the answer is to pause.
- **Before recording: the banner.** `Record` checks first, and `StartRecording` throws
  `InputUnavailableException` as the last line of defence. The banner lists what is attached, plus
  Automatic. Choosing one carries on with the Record that was interrupted, as does plugging the
  missing device back in (`SyncPrompt`), or choosing an input in the main selector.
- **Mid-recording: pause, don't switch.** `Recorder.SyncInput` applies `InputDevices.StepFor`
  after every device change and selection change; the table is the Android app's:

  | State | Input attached? | Step |
  |---|---|---|
  | capturing | no | **pause**, and set `PausedForInput` |
  | paused (either kind) | no | keep |
  | paused for the input | yes (back, or another chosen) | **resume** |
  | paused by the user | yes | keep — a reconnect never ends the user's pause |
  | capturing | yes | keep, moving capture if the device it should come from changed |

- **A dead stream is reopened if its device is still there.** A stream can die with the device
  still listed: the notification hasn't been processed yet, or the device was reconfigured (a new
  format in Sound settings invalidates every stream on it). `OnStreamEnded` reopens at once in that
  case, and pauses only if the reopen fails. A device that drops its stream three times within 10 s
  of reopening is treated as gone, so a flaky device pauses and asks instead of looping.
- **Resume asks as well.** `Resume` returns false while the input is missing and turns the pause
  into one that waits for it, so the banner appears and a reconnect finishes the resume.
- **Choosing the same input again retries.** A device can be attached and still fail to open
  (another app holding it exclusively, or the flaky-device limit). Nothing about the device list
  changes then, so nothing would retry by itself: setting `Input` to the same value while paused for
  the input runs `SyncInput` again, and the banner offers that device for exactly this. The banner's
  wording says "stopped working (…)" rather than "disconnected" in that case.
- **The banner mirrors the recorder.** It is up exactly while `PausedForInput` is set. "Stay
  paused" calls `HoldPause`, which turns the pause into the user's own: the input coming back no
  longer resumes the take (it might have been plugged in for something else), only Resume does.
  When the window isn't in front, its taskbar button flashes and Windows' alert sound plays, and
  the taskbar badge turns to a warning. (The Android app's "Stay paused" only hides its prompt; a
  reconnect still resumes there.)
- **Monitoring follows the same rules,** but simply waits for a missing input, since there is no
  take to pause, and that includes one that goes between the device list and the open. A device
  that is attached but won't open, or keeps dropping out, leaves it waiting with the reason in the
  status line ("Couldn't open … Turn Monitor off and on again to retry": the input selector can't
  re-pick the item it already shows, so restarting monitoring is the retry). The problem is
  cleared by the next successful open, and by monitoring or the take ending.
- **A device lost during the open but still listed is retried.** The list may not have caught up
  with an unplug yet, and then a change follows; but the endpoint may also have been rebuilt by a
  reconfiguration whose notification was already handled, or its driver may keep failing, and then
  the list never changes, so nothing would retry. `LostDuringOpen` keeps the reason as the device's
  problem and retries a second later, three times; after that the take stays paused saying the
  device stopped working (not that it was unplugged), and choosing it again retries. At Record
  (just after the device was plugged in, say) the take starts paused for it and is retried the same
  way. While a try is due (`RetryingInput`) the window says "Reconnecting to …" (and "Paused —
  reconnecting", with the taskbar's paused badge rather than its warning) instead of raising the
  prompt and its alert, which come only once the tries run out. A successful open cancels any
  retry still pending, as do the flaky-device limit and the tries running out by other means, so
  none reopens a device given up on; and a device that leaves the list cancels it too, since it is
  then simply missing, with no problem of its own to report.

### Sample-rate advice

Shared-mode capture always runs at the device's mix rate (its Default Format in Sound settings);
every other rate is converted from it. So the advice compares the requested rate with the mix rate
(`InputDevices.RateAdviceFor`, `DownsampleFrom`):

| Requested | Shown | Why |
|---|---|---|
| = the device's rate | nothing | |
| above it | red warning + "Record at … instead" | Upsampling: a bigger file with nothing more in it. |
| at least 75% of it (44.1 on 48, 88.2 on 96) | red warning + fix | A resample for almost no saving: the Android app's motivating case, the 44.1 kHz default on a 48 kHz USB mic. |
| below 75% of it | grey note | A deliberate size trade (16 kHz for speech): stated, not warned about. |

The two are mutually exclusive by construction, and a test asserts it over every candidate rate.
The fix is only offered when the format can encode the device's rate. When the hardware itself
accepts the requested rate in exclusive mode, the warning says so and links to Sound settings,
which is the way to real 96 kHz: raise the device's format there and the warning goes away. The
Android app inferred the device's rate from the top of its declared list; Windows reports the rate
it runs at, so here it is read, not guessed.

## Gain, clipping and meters

- `Gain.Apply` scales, clamps to [-1, 1] and counts samples at or beyond 32767/32768. That
  threshold catches a converter at its own ceiling too, so the CLIP light works at 0 dB, where the
  Android app's only counted what gain pushed over.
- The CLIP light holds for 1.2 s after the last clipped buffer; the total goes into the "Saved"
  message.
- `LevelMeter` accumulates each channel's peak on the processing thread; the meter control takes the
  peaks once per frame, so no peak between frames is missed. Bars rise at once and fall at 26 dB/s,
  with a 1.5 s peak hold.
- `SpectrumAnalyzer`: 48 log-spaced bands from bin 2 to the top, 70 dB range. Smoothing is
  `max(new, old × decay)`, so a steady tone that reads a hair lower than last time never drops a
  decay step; a band that stops rising falls to 1% in 0.3 s. What the bars show depends neither on
  how the audio arrives nor on the rate (the Android app's analyzer works the same way):
  - it analyses 60 times per second *of audio*, at fixed points in it, inside a buffer when the
    buffer is longer;
  - each analysis looks at a fixed length of time, `WindowSeconds` (2048 frames at 48 kHz),
    Hann-windowed and zero-padded to a power of two for the FFT, so a sound that stops lets go of
    the bars as quickly at 8 kHz as at 192 kHz;
  - the window is at least two hops long, so consecutive windows overlap by half or more and every
    sample weighs at least 0.5 in one of them; with less overlap a click between two windows all
    but vanishes;
  - the view gets the latest analysis, but no lower than the highest each band rose to since its
    previous read (`TakeBands`). A rise is what a read that missed analyses would miss (several
    analysed at once when the processing thread catches up after a stall: a click among the first
    has decayed by the last); a fall it can't miss, so a falling bar shows where it is now rather
    than at the oldest of them. Only rises of the last half second count (each band keeps its rise
    per analysis in a ring of the last half second's, every analysis writing its slot, so a lower
    rise behind a higher one survives the higher one ageing out), so a window
    coming back from minimised doesn't flash a sound long past. The view then raises a bar at once
    and eases it down, so a short sound is drawn at the height the analyzer gave it;
  - after a reset the window starts as silence and the analyses run on the usual grid from the
    first hop, so the first moments after Record or Resume count as much as any.

  The rate comes with every `Push`, and a new one starts the meter afresh. Everything that depends
  on it is one `Geometry`, built per rate and replaced whole. Bins are compared by power, with one
  square root per band, and the smoothing runs under the lock the reader takes, so the bars and
  their rises are one state rather than copies.
- **The meters are cleared on the processing thread,** in order: `ResetMeters` queues a marker
  behind the audio already captured. Cleared from the UI thread, audio still in the queue would
  light them again. `ResetMeters` also hands the meters to that engine: only an engine that was
  handed them clears them at its end, so a take prepared during monitoring and then discarded
  leaves them to the monitoring. And since one engine's end and the next one's audio can still
  meet, `Push` and `Reset` hold a lock of their own (uncontended nearly always: nanoseconds a
  buffer), so the analyzer's arrays are never written by two threads at once.
- Both meter controls pull from their source on `CompositionTarget.Rendering`, and only while there
  is something to draw: when capture or playback stops they ease to zero and unhook. Since they draw every
  frame, nothing that doesn't change is rebuilt per frame: the theme brushes are resource references
  on private dependency properties (so a theme change reaches them without a lookup per frame), and
  the labels and pens are cached until a brush or the DPI changes. The spectrum's gradient copies
  two colours, and a theme brush can change its colour in place without any property change, so it
  is checked against them every frame. What the two controls share is `MeterView`, which also
  hands them the time since the last frame (skipping a frame WPF reports twice): both move by time,
  not by frames, so they look the same on a 60 Hz and a 144 Hz display.
- **The spectrum can't end a take.** It is only a display: should the analyzer throw, the engine
  logs it and carries on without it, rather than letting it fail the take as a write error.
- **The meters show playback too.** The controls read an `IMeterSource`; `MainViewModel.MeterSource`
  is the recorder while the microphone is open (recording or monitoring), otherwise the player's
  `PlaybackMeters` while a recording is loaded, playing or paused, so checking a level is never
  hidden by a recording playing, and a pause or the end lets the bars ease down rather than
  switching them away. `PlaybackFeed` hands it every block it gives the output; the device plays a
  block a buffer later (the output's latency: the one the engine negotiated, `AverageLatency`,
  NAudio's figure for scheduling, not the 100 ms asked for), so blocks wait in a queue until then and are
  analysed, by an analyzer and level meter of its own, when the window reads it: the bars move with
  what is heard, not 100 ms ahead. What the device has been given is heard whatever happens next:
  a seek changes only what is read after it, so the queue stays; a pause stops the device with its
  buffer full, so the queue is held (`Hold`) and, on Play, due as long after then as it was after
  the pause (`Resume`). Blocks heard more than 0.25 s before a read are dropped unanalysed: the
  meters were showing the microphone meanwhile, and old sound would flash up. A drop also resets
  the analyzer and level meter, whose bands decay only as they analyse: played to its end and
  played again later, a recording's bars would otherwise start from the end's spectrum. The queue holds 256
  blocks at most, for a window that stops reading. A file the spectrum can't analyse (a rate too
  low for its bands) is logged once and leaves the bars empty while the level meter carries on, as
  in a take. A new source the controls go on reading (the microphone opened during playback)
  starts them afresh (`MeterView.Clear`): eased over instead, the bars and peak marks of what was
  playing would stand over the microphone's (a hold mark re-takes the easing bar's level), and
  rises are instant, so the new source shows at once. A new source they stop reading lets them
  ease down. Which it is is judged at the next frame, once `IsActive` has caught up: the two
  bindings change together, in whatever order they are told, so nothing depends on that order. `LevelMeter` has no channels until audio says how many, so a mono file's meter starts
  with one bar rather than two.

## A take keeps what it captured

- **Every take ends through `Takes.End`**, on the processing thread, after the queue drains:
  whatever was captured is finalised, error or not. A take that captured nothing is discarded,
  error or not: Media Foundation refuses to finalise a file with no samples (which left a broken
  `.m4a`), and an empty WAV is no use either; the status line says nothing was recorded. A failure
  to finalise never deletes a file with anything in it; one that failed before writing anything
  leaves an empty file, which is removed rather than reported as saved. Whether a file was kept is
  known from what the take did, not asked of the drive afterwards, which on a share that has just
  dropped would say no; only its size is read, and left out of the message when it can't be.
  (The Android app keeps an empty take that ended cleanly.)
- **What ends a take early:** a capture failure that isn't a lost device, an encoder failure (disk
  full, drive removed), the drive falling below 64 MB free (checked every 2 s, so the file can still
  be finished), Windows ending the session (`OnSessionEnding` → `StopNow`, synchronous), the app
  exiting, or an unhandled exception that will end the process. Each reports what was kept.
- **`StopNow` leaves the window idle.** Windows can still cancel a shutdown after the app has
  answered, and the window then carries on, so the synchronous stop raises `StateChanged`, unlocks
  the panel and puts the saved file in the status line (no dialog: Windows may be waiting). After an
  unhandled exception the save is handed to the UI thread; it runs on the faulting thread instead
  only if the UI thread never starts it, so the file is never finalised by two threads at once, and
  then without notifying anyone (`StopNow(notify: false)`): the window belongs to the stuck thread.
- **An error during startup exits.** An error on the UI thread is otherwise reported and the window
  carries on; before the main window has loaded there is no window to carry on in, so the app
  reports that it couldn't start and exits rather than lingering without one.
- **The finishing thread is a foreground thread,** so the process can't exit with a take half
  finalised.
- **WAV survives being cut off.** The header is complete from the start with its sizes marked
  unknown (0xFFFFFFFF, read by ffmpeg and libsndfile as "to the end of the file") and is rewritten
  with the true sizes about once a second, with the file flushed to disk each time
  (`FlushFileBuffers`, not just to Windows' cache, so a power cut is covered as well as a crash); a
  reader that trusts the sizes then loses at most the last second. A `JUNK` chunk reserves room for `ds64`, so a file past
  4 GB is rewritten as RF64 in place, header length unchanged. An odd-sized data chunk gets its pad
  byte.
- **Opus survives too:** a page roughly every second, flushed to disk; ffmpeg reads an unfinished
  stream up to its last page. `Finish` pushes the encoder's lookahead out with silence and sets the final granule to
  the exact captured length, so decoders trim the padding (ffmpeg decodes a 48 kHz take to the exact
  sample count).
- **M4A survives too, by being recorded in fragments.** A plain MP4's index (`moov`) is written
  at the end, so one cut off before it is unplayable, even by ffmpeg. The sink writer is created
  for fragmented MP4 instead (`MFTranscodeContainerType_FMPEG4`): a `moof`+`mdat` fragment about
  every third of a second, which Media Foundation hands to the file in bursts, the first after 2 to
  2.5 s, then every 0.5 to 1.5 s (measured), so a crash loses the last two or three seconds. A copy
  of a take as it stood at any moment (what a crash leaves) plays in Media Foundation and ffmpeg;
  so does a take whose writes started failing (the encoder then throws, and the recorder keeps it).
  Media Foundation reports such a file as 0 long, so `Mp4Fragments` reads its length from the
  fragments' sample durations (the list's length, and the player's via `PlaybackSource`).
- **WMA keeps its whole packets.** Media Foundation's WMA writer writes fixed-size ASF packets as
  it goes, holding back a few seconds (a 6 s take released unfinished left 2.5 to 3.8 s), and
  rewrites the header only when it finishes. A cut-off one keeps the placeholder header: no length,
  no packet count, the broadcast flag set; Media Foundation plays it as 0 long and can't seek in
  it. `AsfPackets` reads where its audio ends from the last packet that parses (looking back past
  zeros a crash may leave): that packet's latest payload presentation time plus its duration, less
  the preroll, which matched a full decode within 2 ms at every rate tried. Other writers split
  objects across packets; a last object that goes on in a packet never written never decodes, so
  the audio ends where it would have begun, at its presentation time (audio objects follow one
  another without gaps). A
  packet size larger than 1 MB, or larger than the data, is a damaged header and isn't read. The
  list shows that length, and the player reads the file through `OpenRepaired`, a read-only view
  whose first bytes are the header with the length, packet count and sizes filled in and the file
  marked seekable, so Media Foundation plays and seeks it as a finished file. The file itself isn't
  changed. Should that view fail, the file plays as Media Foundation reads it, without length or
  seeking, as before.
- **A finished M4A is made plain again** (`Mp4Remux`, from `Finish`): a source reader hands the
  encoded samples, undecoded, to a second sink writer making a plain MP4 beside it (`.m4a.remux`),
  which replaces the take only once it is finished and as long both as the samples copied and as
  what was recorded (frames over rate, within two AAC frames), so a read of the fragments that
  stopped short can't cut the take; the copy is deleted whatever goes wrong. When something waits
  on the finish (Windows ending the session, the app exiting: `StopNow`), the take is finished
  with `FinishQuickly` instead, which leaves it fragmented: it plays, and the rewrite would hold
  up the session's end. It needs the
  file's size again in free space, so it is skipped when there isn't that (plus 64 MB) on the drive.
  Media Foundation accepts an output it can't create without a word and then waits for ever (in
  `WriteSample`'s throttling or in `Finalize`), so the copy's file is created by .NET first, which
  fails at once, and the whole copy runs on its own thread under a time limit (30 s plus a second
  per MB); past it, the take finishes as it is and the copy, should it ever end, leaves it alone.
  Whenever the rewrite doesn't happen, the take stays fragmented, which plays as well, and the log
  says why. A copy left by an app ended mid-rewrite is deleted at a later listing of the folder,
  once nothing has written to it for ten minutes (a rewrite under way writes all the time).

## The recordings list

`RecordingsViewModel` lists the save folder's audio files, watches it with a `FileSystemWatcher`
(debounced 300 ms), and keeps unchanged items so the selection survives a refresh. The take being
recorded changes every second, so the watcher ignores changes to it and its size is updated from the
recorder's own tick instead of by re-listing the folder each second. Lengths are read in the
background (`RecordingInfo`: WAV and Ogg Opus parsed directly, everything else through Media
Foundation, and an M4A or WMA it calls 0 long, one cut off mid-take, measured from its data with
`FromData`) and cached by path, size and time; any file can sit in the folder, so reading one never
throws (it reads as unknown), and the last Ogg page is only trusted when its CRC checks out. The file
being recorded shows "Recording…" and isn't probed.

The recording in the player is marked in the list (`RecordingItem.IsInPlayer`, `IsPlayingNow`):
`RecordingsViewModel` re-marks the rows when the player's recording, its opening, its playing or
its error changes, and after every listing, since a file that changed is listed as a new row. One
being opened is marked as playing, which it is about to; one that couldn't be opened or played is
still named in the player (Play tries again) but not marked, the bar saying why. A rename replaces
the row at once, its length and selection kept, rather than at the next listing, which a slow
share can keep waiting, so the mark goes with it. A row renamed before its length was read is
measured itself: the old name's probe lands on the old row, and a listing doesn't probe a row it
already has.

Delete goes to the Recycle Bin (`SHFileOperation` with `FOF_ALLOWUNDO`). The app asks first, so
Windows' own confirmation is off, but not its warning for a file that can't be recycled
(`FOF_WANTNUKEWARNING`): without it, a file on a network share or a drive with no Recycle Bin would
be destroyed without a word.

### Repairing an unfinished recording

The length probe is `RecordingInfo.Inspect`, which also says whether a recording is *unfinished*:
cut off mid-take, or finished in a hurry. This app plays such a file as it is; other players may
not. Three kinds are told apart, each from what the file itself says, in the same read as the
length:

- a WMA that Media Foundation calls 0 long and whose packets give a length (`AsfPackets`): its
  header is still the one written at the start;
- an M4A or MP4 with a top-level `moof` and audio to keep (a length, Media Foundation's or its
  whole fragments'): recorded in fragments and never rewritten as a plain MP4 (a take cut off, or
  finished with `FinishQuickly`). One cut off inside its first fragment has nothing to keep, so it
  isn't marked. `Mp4Fragments.Read` walks the top-level boxes once for both; it reads the boxes'
  bodies, to measure the fragments, only when Media Foundation doesn't know the length;
- a RIFF WAV whose data size was never filled in (0xFFFFFFFF) or claims more than is on disk
  (`WavLayout.SizesRight`). RF64 isn't repaired.

The list marks such a row (a caution sign before its name, with a tooltip), and **Repair…** in its
menu runs `RecordingsViewModel.RepairAsync`. The recording is never left with fewer than one good
copy:

1. The player lets go of the file, and `RecordingRepair.WriteRepaired` writes the whole copy beside
   it as `<name>.repairing`, once the drive has room for it and 64 MB to spare (a take may be
   recording there; `StorageInfo.RoomFor`, which the finish-time rewrite asks too): the WMA through `AsfPackets.OpenRepaired`, the M4A remuxed straight from the
   recording by `Mp4Remux.WritePlain` against the length its fragments give, the WAV with both
   sizes filled in and cut to its last whole frame.
2. The copy only counts once it reads back, as the recording's own type (`Inspect`'s
   `asExtension`: the copy's name ends in `.repairing`), as finished and as long as the recording:
   within 0.1 s for WMA and WAV, and for an M4A within the remux's own tolerance
   (`Mp4Remux.Tolerance`: AAC's 1024-frame blocks are longer at a low rate), so a copy the remux
   accepts isn't refused here. Any failure so far removes the copy and leaves the recording as it
   was.
3. `RecordingsViewModel.PutInPlace` puts the copy in the recording's place in one step
   (`File.Replace`), keeping the original as `<name> (original).<ext>` (numbered if taken), and puts
   the recording's creation and modified times back (in UTC, which the hour a clock change repeats
   can't confuse), so its row keeps its place in a newest-first list; dates that can't be set are
   logged, and the repair stands. `ReplaceFile` can fail having moved the recording aside already:
   then the recording goes back to its name. The copy is only removed while the recording is in
   place; should it not be, both stay, and the message says where.
4. The row is replaced with what is now on disk, keeping its selection, before the bin step, whose
   question (a share with no bin) can wait on the user. Until the repair ends, a listing leaves the
   row alone, though its file changed: a row removed and listed anew loses its selection.
5. The original goes to the Recycle Bin. Should the bin refuse it, it stays beside the repaired
   one, listed, and the user is told so.

A `.repairing` file
left by an app ended mid-repair is removed at a later listing, once ten minutes old, as an M4A
rewrite's leftover is, but only while its recording is there: with the swap in one step, a copy only
exists before it, and one whose recording has gone may be all that is left of it. The recycle step
is injected (`RecordingsViewModel`'s constructor), so the tests keep out of the real Recycle Bin.

## The player

`PlayerViewModel` holds one recording at a time for the bar under the list; `AudioPlayer` (Core)
plays it to the default output through NAudio's `WasapiPlayer` in shared mode, following the
default device when it changes (which is why the output is activated asynchronously).

- **The readers.** `PlaybackSource` picks one by type. WAV goes through `WavReader`, which reads the
  header with `WavLayout`, the parser `RecordingInfo` uses for lengths, so a take that was cut off
  plays exactly the length the list shows. Ogg Opus goes through `OggOpusReader`: Concentus decodes
  at 48 kHz, the pre-skip is dropped and the last whole page's granule ends it, so a sound plays at
  the moment it was recorded. Opening indexes the page headers (bodies skipped); a seek starts from
  the latest page that begins a fresh packet 80 ms or more before the target (RFC 7845's pre-roll)
  and discards up to it, so seeks are sample-accurate. Packets split across pages (other writers
  do it; this app's never does) are joined, a page failing its CRC is skipped, a damaged page header
  is searched past for the next page (accepted only as a whole page with a good CRC, since "OggS"
  can occur in the audio), and a file cut off mid-page ends at its last whole page. The decoder is
  Concentus's managed one, as the encoder's. A WAV of anything but integer PCM or float (µ-law,
  ADPCM) goes to Media Foundation, as does anything else. A file Media Foundation calls 0 long is
  one cut off mid-take: an M4A gets the length its fragments give, and a WMA is read through
  `AsfPackets.OpenRepaired` (see *A take keeps what it captured*), the wrapper closing the view
  with the reader, which doesn't.
- **The position bar's end** is the length; while it isn't known (nothing loaded, or a recording
  that doesn't say), it is the furthest the recording has played since it was opened (a seek back
  doesn't shrink it), and at least a second (`PlayerViewModel.SliderMaximum`): a slider whose end
  is its start draws its thumb at the end.
- **No waiting on the UI thread.** Opening reads the file (index included), so it runs on the pool;
  closing waits for the output thread, which may be stuck on a dropped share, so it runs there too.
  A seek isn't done in place: `PlaybackFeed` hands it to the output thread's next read, so the
  reader is only ever used by that thread and the slider never blocks. Each open and close is
  tracked; an open overtaken by another choice (or by a release) disposes what it opened.
- **Renaming and deleting the recording that is playing.** Every reader shares delete access
  (Media Foundation's too, measured), so a rename goes through under the open file and the player
  plays on under the new name (`Renamed`). A delete first awaits `ReleaseAsync`, which waits for any
  open or close of that file still under way, so nothing plays on from the Recycle Bin.
- **Ending and failing.** At the end the bar shows the full length and Play starts again from the
  beginning. An output that fails (the device removed and nothing to follow) closes the recording
  but keeps it named, so the play button opens it afresh.

## Notification area and system-wide shortcuts

Both belong to the window (`MainWindow.Tray.cs`), not the view model: they are ways of reaching the
same commands, like the menu and the taskbar thumbnail buttons. `ApplyShellSettings` sets both up
once the window has a handle and again after Settings.

- **`TrayIcon`** wraps `Shell_NotifyIcon` (version 4) with a hidden top-level window of its own
  for the callbacks: top level because Explorer broadcasts `TaskbarCreated` to top-level windows
  only, and an icon not added again then is gone until the app restarts. The image is the app's
  icon with the taskbar's badge (`TaskbarState`), rendered by WPF at the notification area's pixel
  size for the system DPI and handed over as a 32-bit HICON. WPF renders premultiplied alpha and an
  icon is read as straight alpha, so `Render` converts it; without that every soft edge draws dark.
  The icon is redrawn only when the state changes; the tooltip (the window title, with the timer)
  is updated alone.
- **Shown, or not.** The shell refuses the icon before the taskbar exists (an app started with
  Windows) or while Explorer restarts; the icon is added again whenever `TaskbarCreated` arrives,
  whether or not it was shown before (an add that fails because the icon is already there is
  recognised by a modify that succeeds). Hiding to the notification area, and notifications in place
  of dialogs while hidden, only happen while the shell has the icon (`IsShown`); otherwise the
  window stays (or comes back) and the dialog is shown.
- **While a dialog has the window** (Settings, a question), the icon's menu offers only "Show":
  a take or an exit started from it would act behind a dialog whose answer is still to come.
- **The menu** is a WPF `ContextMenu` opened at the point the shell gives, converted to device-
  independent units. The shell lets the process it notified take the foreground; the menu's window
  takes it (`SetForegroundWindow`), or the menu wouldn't close when the user clicks elsewhere.
- **Minimize to the notification area** hides the window when it is minimized (only while the
  icon is shown, so the window can always be brought back, and not while a dialog has it
  disabled, which would go with it); turning the icon off shows a hidden window. Closing during
  a take asks its question after `OnClosing` has returned: a window can't be shown again while it
  is closing, and the icon may need to show it while the question is up.
  While the window is hidden, errors and the missing-input prompt's attention go to a Windows
  notification from the icon instead of a dialog nobody can see.
- **`GlobalHotkeys`** registers `RegisterHotKey` shortcuts on a message-only window, with
  `MOD_NOREPEAT` so holding a shortcut doesn't toggle a recording on and off. Windows refuses a
  combination another app holds; the refused ones are said in the status line and logged. They are
  unregistered while Settings is open, so pressing the current shortcut in its box records it
  there instead of starting a take.
- **`Hotkey`** is the combination and its text in the settings ("Ctrl+Alt+R"; parsed in any case
  and order). It refuses what would take keys other apps rely on: it needs the Windows key or two
  of Ctrl, Alt and Shift (one being Ctrl or Alt), so neither Ctrl+C nor Alt+F4 can be captured by
  a slip in the shortcut box. F13 to F24 are allowed alone: no ordinary keyboard has them, and foot
  pedals and macro pads send them. On a layout with AltGr, Windows takes Ctrl+Alt for AltGr, so
  Ctrl+Alt+Q types @ on a German keyboard: `KeyboardLayouts.Typed` asks each installed layout
  (`ToUnicodeEx`; a shortcut takes the key whichever layout the app in front uses), and a
  combination that types a character on any of them is refused in the shortcut box and not
  registered (and said) when the shortcuts are applied. Setting them up can't stop the app
  starting: a failure is logged and said in the status line.

## Testing

`tests/VoiceRecorder.Tests` (xUnit, `dotnet test`):

| Tests | Cover |
|---|---|
| `EncoderTests` | Every encoder end to end: WAV headers (16/24-bit, unfinished, RF64, pad byte), Opus pages, CRC, granules and a full decode, AAC and WMA read back through Media Foundation, and every offered AAC/WMA mode encoded and read back. |
| `RecordingInfoTests` | Reading lengths, including an unfinished WAV, and a WMA cut off mid-take (measured from its packets against a full decode, played and seeked through the corrected header, the file let go and left unchanged; zeros after its last packet ignored), and a last object cut off in a packet never written ending the audio where it begins. |
| `RecorderTests` | The recorder through a fake backend: unplug/replug, the user's pause surviving a reconnect, Automatic following the default, reopening a reconfigured device, the flaky-device limit, retrying a device that failed to open, "Stay paused" holding through a reconnect, failures keeping the take, an empty take leaving nothing, a take that can't start removing its reserved file, an empty file after a failed finish not kept, the report's size, `StopNow` returning the window to idle (and notifying nobody from the fatal-error path), a listed device lost during the open retried and then reported (a take started on one starting paused, retrying flagged until the tries run out, a successful open, opens past the limit and the device leaving the list each ending the retrying), a failing spectrum not ending the take, disposing mid-monitoring and mid-take, low disk (checked off the owning thread), gain and clipping, monitoring (waiting for a device lost during the open, reporting one that won't open or keeps dropping out, retrying on restart). |
| `RecorderApartmentTests` | A take driven from an STA thread with the real AAC encoder. |
| `BackgroundQueryTests` | A stuck query holding one thread with only the latest question answered, a repeated question keeping the answer in hand, a failing query (or error sink) not stopping the next, and an apply failure told apart from the query's. |
| `SetupViewModelTests` | The next-recording panel: timestamp names renewed at the take, typed and remembered names kept, a settings change renewing a name the app chose but keeping a typed or picked one (even a pick of the name already shown), settings changed during a take waiting for its end, format changes landing on accepted rates, the format coming back as it was left after a restart (a reset included) and still following or ignoring a Settings change as before, a defaults change made during a take kept by a run that ends before the take does, a panel left at the defaults following them when the encoders differ next time. |
| `MainViewModelTests` | The main window's view model on a running dispatcher: the panel's format saved a second after a change, or at exit, and the next run's panel starting from it. |
| `RepairTests` | Unfinished recordings told from finished ones, and made whole: a WMA cut off mid-take (its corrected header written out, then seekable), an M4A left in fragments (rewritten as a plain MP4), a WAV whose sizes were never written (filled in, its samples unchanged, a stray byte dropped), each as long as before, read back as its own type though named `.repairing`; an M4A as a crash leaves it (copied mid-take) repaired too; finished WMA, M4A and WAV not marked. |
| `RecordingsViewModelTests` | Renaming (the extension kept, never overwriting, a change of case alone, a name Windows won't take, the list following at once, a row renamed before its length was read measured); leftover copies swept: an M4A rewrite's once stale, a repair's only while its recording is there; a repair's swap failing halfway putting the recording back, and one that can't keeping the copy. |
| `M4aTests` | A copy of a take mid-recording (what a crash leaves) playing, with its length read from the fragments and a seek in it; a take cut off inside its first fragment's audio of unknown length rather than 0, and not marked for repair; a take never finished left playable; a finished take a plain MP4 whose click is still where it was recorded; a rewrite that can't be made leaving a playable fragmented file; a rewrite that hangs given up on. |
| `PlaybackTests` | The readers: Opus played back to the exact recorded length at several rates, a click heard when it was recorded (the pre-skip dropped), seeks to the sample, packets split across pages, a file cut off mid-page, a page failing its CRC, Vorbis refused; WAV whose sizes were never written or that claims more than is on disk, 24-bit with a seek; M4A through Media Foundation; a seek handed to the output thread. |
| `PlayerViewModelTests` | The player bar over a fake output, on a UI thread with a running dispatcher: opening off that thread, a later choice winning over a slow open, an open that fails, the end and playing again, a failed output reopened by the play button, dragging the position, letting go waiting for an open under way, renaming the recording that is playing, the list marking the recording in the player (playing, paused, another chosen, a row listed anew, renamed before the next listing) but not one that wouldn't open, a repair putting the whole copy in place (its dates kept, its row still selected) and the original in the Recycle Bin, or beside it when the bin refuses it, the repaired row shown and left alone by a listing while the bin asks; the position bar's end before anything is loaded, kept after a seek back, and forgotten with the recording. |
| `PlaybackMetersTests` | The playback meters on a hand-stepped clock: a block shown once it is heard, not when handed to the output; sound heard long before a read not shown, and the bars starting afresh after it; what the device had before a seek still shown; a pause holding the queue until Play; a rate the spectrum can't analyse still showing its level. |
| `ExclusiveCaptureTests` | Integer and float samples read with their sign and their channels mapped, the mode stored by name, which rates are captured as they are, and the panel's notes (native, falling back, and left to the window during a take); with `RecorderTests`, an exclusive open refused recording shared and saying why. |
| `KeyboardLayoutsTests` | Ctrl+Alt typing a character with AltGr (German, loaded for the test and unloaded after when the machine hasn't it) and the default shortcuts typing nothing; nothing typed without Ctrl and Alt together. |
| `HotkeyTests` | Shortcut text written and read back (key names, aliases, punctuation), combinations refused (one modifier, none, two keys, numbers and lists), the default settings, and the two shortcuts having to differ. |
| `TrayIconTests` | The icon's pixels: straight alpha, the badge in its corner per state, the rest untouched. |
| `RecordingInfoRobustnessTests` | A damaged Ogg tail doesn't fool (or crash) the length reader. |
| `InputDevicesTests` | Matching, the pause/resume table, labels, the rate advice (and its disjointness), mono detection, and which capture errors count as a lost device. |
| `RulesTests` | Format specs and capabilities, the stored defaults and next-recording spec made valid (a hand-edited rate or channel count, a format unknown or unavailable here), gain, file naming, storage text, the settings store, capture modes, the analyzer (a steady tone held; a short sound at full height, a falling bar at its latest analysis and the bars falling alike whatever the buffer size; the bars holding between analyses; an unread rise dropped once old, a later lower one outliving it; sound right after a reset counting like sound later; analyses per second, letting go, and window overlap alike at every rate) and FFT, the level meter. |

The fake backend and fake encoder make the recorder's rules testable without hardware; the
encoder tests use the real encoders, so they need Windows with Media Foundation. What can't be
covered without hardware (a real USB mic unplugged mid-take) is listed in `known-issues.md`.
