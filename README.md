# Voice Recorder (Windows)

A no-frills voice recorder for Windows that records to **WAV**, **M4A (AAC)**, **Opus** or **WMA**,
lets you pick the exact format, sample rate and bitrate for each recording, and saves into any folder
you choose. It is the desktop sibling of the Android
[Voice Recorder](https://github.com/inhahe/VoiceRecorder): the same features, with a window laid
out for a desktop rather than a phone.

## Download

From [Releases](https://github.com/inhahe/DesktopVoiceRecorder/releases), either of two builds of
the same app:

- **VoiceRecorder.exe** has .NET built in: download it and run it, with nothing to install.
- **VoiceRecorderNF.exe** ("no framework") is much smaller, but needs the
  [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64). Without it,
  Windows says so when the app starts and offers the download page.

Both keep their settings in the same place, so you can switch from one to the other.

## Features

- **Four formats:** WAV (lossless PCM, 16- or 24-bit), M4A (AAC), Opus (Ogg) and WMA. AAC and WMA
  use the encoders built into Windows; Opus is encoded by the app itself.
- **Only what works is offered:** the sample rates and bitrates in each list are the ones that
  format's encoder actually accepts on your PC, read from the encoder. Windows' WMA encoder offers
  each bitrate only at some rates, Opus can't encode 44.1 kHz at all, and AAC tops out at 48 kHz
  (96 kHz in stereo at 320 kbps). Changing format moves the chosen rate and bitrate to the nearest
  ones the new format supports rather than failing.
- **Next recording panel:** the name and format of the next take are always on screen, beside the
  recorder. They start from your defaults (set in **Settings**) and stay as you set them, for
  further takes and the next time you start the app; **Reset to defaults** and **Make these the
  defaults** say which is which. Defaults changed during a recording apply once it ends.
- **File names:** each recording is named before it starts, never after. The panel previews the
  file that will actually be written (*"Will save as Interview_3.m4a"*). A pattern in Settings
  makes fresh timestamped names (`'Recording_'yyyyMMdd_HHmmss` by default); a timestamp name you
  haven't edited is the time the recording starts, not the time the window was opened.
- **File name history (multiple takes):** the app remembers the last 12 names you used. A new
  recording starts with the previous one's name; the **▾** button lists the remembered names and a
  fresh timestamp, and typing offers matching names. Repeated takes never overwrite: they get `_2`,
  `_3`, … Turn the prefill off, or forget names, in **Settings**.
- **Input selection:** pick any attached microphone, USB interface or headset, or **Automatic**
  (Windows' default recording device, whichever that is). The list updates as devices come and go,
  shows each one's connection, rate and channel count, and the choice is remembered, including when
  the device comes back on another USB port. While recording, the window says which device the
  audio is coming from. You can switch inputs mid-recording; the file carries on.
- **No silent fallback to another mic:** if the input you chose isn't connected when you press
  **Record**, the app says so and asks you to pick one instead of recording from something else;
  plugging it in carries on by itself. If it is unplugged *during* a recording, the recording
  **pauses**, so the file gets a gap rather than a stretch from the wrong mic, and resumes on its own
  when you plug it back in or choose another. A device that is attached but momentarily won't open
  (just plugged in, or reconfigured in Sound settings) is retried by itself for a few seconds, the
  window saying it is reconnecting; this also covers pressing **Record** the moment a mic is
  plugged in, when the recording starts paused and picks up as soon as the mic answers. If it keeps
  failing (another app has taken it over, say), the banner says so, and choosing it again there
  retries. A pause you made yourself is never resumed for you, and **Stay paused** in the banner
  makes the pause yours.
  If the window isn't in front, its taskbar button flashes and Windows plays its alert sound.
  **Automatic** is the exception: it follows Windows' default device, as its name says.
- **Sample-rate advice:** the panel compares your rate with the rate Windows runs the input at. A
  rate above it (upsampling: a bigger file with nothing more in it) or just below it (44.1 kHz on a
  48 kHz USB mic: a resample for almost no saving) gets a red warning with the fix one click away.
  If the hardware itself could run at the higher rate, the warning says so and links to Sound
  settings. A rate well below the device's (16 kHz for speech) gets a quiet grey note instead.
- **Mono microphones:** asking for stereo from a microphone whose hardware is mono gets a note: both
  channels would carry the same sound at twice the size.
- **Pause / resume:** paused spans are left out of the file and the timer, and the microphone is
  released while paused.
- **Mic gain:** a −20 … +24 dB slider, adjustable before and during recording. Gain is applied to
  the captured samples, so the file and the meters match. Double-click the slider, or click
  **Reset**, to return to 0 dB.
- **Meters:** a live frequency spectrum and a peak level meter per channel (with peak hold), and a
  **CLIP** light that comes on whenever samples hit full scale, whether gain or the source put them
  there. If anything clipped, the "Saved" message says so. While a recording plays, the spectrum
  and the level meter show what is playing, in step with what you hear, unless the microphone is
  open (recording or Monitor), which they show instead. The CLIP light is always the microphone's.
- **Monitor:** opens the microphone for the meters without recording, so you can set the gain
  before you start. Nothing is saved. If the microphone can't be opened, the window says why;
  turning Monitor off and on again retries.
- **Microphone processing:** **Settings → Microphone processing** chooses **Standard** (what the
  driver normally does), **Voice processing** (echo cancellation, noise suppression and level
  control, where your driver or Windows provides them), **Raw** (bypassing Windows' and the
  driver's effects) or **Exclusive** (the microphone for this app alone, recording at the
  recording's own rate straight from the hardware when it runs at that rate: a 32 kHz take from a
  microphone Windows runs at 48 kHz is captured at 32 kHz rather than converted, and the panel
  says so). In Exclusive, Windows' microphone level doesn't apply (use the gain slider), and other
  apps can't use the microphone while you record or monitor; if one already is (a call, say), or
  the hardware doesn't run at the rate, the recording is shared as in Standard and the window says
  why. A device with no raw mode uses Standard, and the window says so too.
- **An error doesn't cost the whole recording:** if capture or writing fails partway, the recording
  stops at once and everything recorded up to that point is saved, and the app tells you so. The
  same happens when Windows shuts down or logs off mid-recording, or the drive is almost full (the
  recording stops with 64 MB to spare, so the file can still be finished). A take stopped before
  any audio arrived leaves no file behind.
- **Crash-safe recordings:** a WAV recording rewrites its header with the true size every second,
  and an Opus recording writes a page every second, each flushed all the way to disk, so a recording
  cut off by a crash or a power cut still opens, missing at most the last second. An M4A recording
  is written in fragments while it records (and made an ordinary M4A when it ends), so one cut off
  by a crash still plays, missing at most the last two or three seconds. A WMA recording cut off by
  a crash plays up to its last whole packet, a few seconds short of the end. WAV files past 4 GB
  become RF64 automatically.
- **Repair:** a recording cut off mid-take, or finished in a hurry (Windows shutting down during
  the take), plays in this app as it is, but other players may show no length, refuse to seek,
  or not play it at all. The list marks one with a warning sign; right-click it and choose
  **Repair…** to make it whole: a WMA gets its header finished, an M4A left in fragments becomes an
  ordinary M4A, a WAV gets its sizes filled in. A complete copy is made and checked first, then
  takes the recording's place (keeping its date), and the original goes to the Recycle Bin, so
  nothing is lost. Where there is no Recycle Bin (some network shares), the original is kept beside
  it as "*name* (original)".
- **Recordings list:** the recordings in the save folder, with their length, size, type and date,
  kept up to date as files appear. Right-click to open one in another app, show it in Explorer,
  copy the path, rename (**F2**) or delete to the Recycle Bin (**Del**). A file that can't go to the
  Recycle Bin (on a network share, say) isn't deleted without Windows asking first. Drag
  recordings onto another app or folder to copy them there. Filter by name with **Ctrl+F**. The
  recording in the player is marked: a speaker beside its name while it plays, a pause sign while
  it is paused.
- **Player:** double-click a recording, or select it and press **Enter** or **Space**, to hear it
  in the bar under the list: play and pause (**Space**), back to the start, and a position bar to
  click or drag. It plays every format the app records, Opus included, which Windows itself may
  not be able to open, and whatever else Windows can (MP3, AAC, FLAC). Renaming the recording that
  is playing doesn't interrupt it; deleting it stops it.
- **Storage estimate:** how many hours of audio fit in the save folder at the current settings.
- **Microphone privacy:** if Windows' privacy settings block microphone access, the window says
  which switch to turn on and opens the right Settings page.
- **Taskbar:** a red badge while recording, a pause badge while paused, a warning badge when the app
  needs you; Record, Pause and Stop buttons in the taskbar thumbnail; the timer in the title.
- **Notification area:** an icon by the clock wears the same badge, with the timer in its tooltip.
  Click it to bring the window back; right-click it for Record, Pause, Stop and save, and Exit. With
  **Minimize to the notification area** on, minimizing takes the window off the taskbar, and an error
  while it is hidden arrives as a Windows notification. **Settings → Notification area and
  shortcuts** turns the icon off.
- **System-wide shortcuts** (off until you turn them on in the same section): **Ctrl+Alt+R** records,
  or stops and saves, and **Ctrl+Alt+P** pauses and resumes, whichever app is in front. Click a box
  and press a combination to change one: the Windows key or two of Ctrl, Alt and Shift with any
  key (or F13–F24 alone, for a foot pedal), so it can't take Ctrl+C or Alt+F4 from other apps, nor
  a character one of your keyboard layouts types with AltGr (Ctrl+Alt+Q is @ on a German keyboard).
  A combination another app already holds is reported in the status line.
- **Light and dark:** follows the Windows theme.

### Keyboard shortcuts

| Keys | Action |
|---|---|
| Ctrl+R | Record |
| Ctrl+P | Pause / resume |
| Ctrl+S | Stop and save |
| Ctrl+M | Monitor input levels |
| Ctrl+N | Edit the next file name |
| Alt+Down / F4 | In the file name: list the remembered names and a fresh timestamp |
| Ctrl+F | Filter the recordings |
| Ctrl+, | Settings |
| F5 | Refresh the recordings |
| Enter / Space | Play the selected recording / play or pause it |
| F2 / Del | Rename / delete the selected recording |

These work in the window. The system-wide ones (Ctrl+Alt+R and Ctrl+Alt+P unless you change them)
work anywhere once turned on in Settings.

## Requirements

- Windows 10 or 11, 64-bit.
- For `VoiceRecorderNF.exe`, or a `build.bat` build, the
  [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). `VoiceRecorder.exe`
  from Releases, and `build.bat self-contained`, have it built in.
- WMA and AAC use Windows' own Media Foundation encoders. Windows "N" editions ship without Media
  Foundation until the Media Feature Pack is installed; there, those formats are listed but disabled.

## Building

From the project folder:

```
build.bat
```

builds, runs the tests, and puts `VoiceRecorder.exe` in the project folder (framework-dependent,
single file). `build.bat self-contained` bundles the .NET runtime instead (a larger exe that needs
nothing installed). Or open `VoiceRecorder.slnx` in Visual Studio 2022 17.14 or later.

The version lives in `Directory.Build.props` (`<Version>`).

## Where things are kept

| What | Where |
|---|---|
| Settings | `%APPDATA%\VoiceRecorder\settings.json` |
| Log | `%LOCALAPPDATA%\VoiceRecorder\log.txt` (Help → Open log folder) |
| Recordings | The folder you chose; `Documents\Voice Recordings` by default |

Setting the environment variable `VOICERECORDER_HOME` to a folder keeps the settings and the log
there instead, for a portable copy or a test run.

## How it works

| Project / file | Role |
|---|---|
| `src/VoiceRecorder.Core` | Everything that isn't UI. |
| `Recording/Recorder.cs` | Owns a recording: which input, pausing, losing and regaining a device, ending a take so it is kept. |
| `Recording/CaptureEngine.cs` | The processing thread: gain, clip counting, meters and the encoder. |
| `Capture/WasapiBackend.cs` | Capture devices and streams through WASAPI; device-change notifications. |
| `Capture/CaptureMode.cs`, `MicrophonePrivacy.cs` | Processing modes; Windows' microphone privacy switches. |
| `Devices/InputDevices.cs` | The rules for choosing, matching and losing an input, and the sample-rate advice. |
| `Encoders/` | `WavEncoder` (+ `WavHeader`, RF64), `OggOpusEncoder` (+ `OggPageWriter`), `MediaFoundationEncoder` (AAC, WMA). |
| `Formats/` | Formats, specs, and each encoder's accepted modes (`FormatCapabilities`, `EncoderCatalog`). |
| `Audio/` | Gain, sample conversion, the spectrum analyzer and FFT, the level meter. |
| `Files/` | File naming and history, free space, reading recording lengths. |
| `Settings/AppSettings.cs` | The settings and their JSON store. |
| `Interop/MediaFoundation.cs` | COM interop for Media Foundation's sink writer. |
| `src/VoiceRecorder` | The WPF app: main window, Settings, dialogs, view models, the meter controls. |
| `tests/VoiceRecorder.Tests` | Unit and integration tests (xUnit). |

`design.md` explains how the pieces fit together and why; `known-issues.md` lists limitations.

## Licence

MIT; see [LICENSE](LICENSE). Bundled libraries: NAudio (MIT) and Concentus (BSD 3-clause); their
notices are in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) and in Help → About.
