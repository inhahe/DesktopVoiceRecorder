# Voice Recorder (Windows) — project instructions

C# / .NET 10 / WPF. The desktop sibling of the Android app in `..\mobile voice recorder`; features
are meant to match it, with a desktop UI.

- `README.md` is the user-facing document: keep it current with every user-visible change.
- `design.md` records how the pieces fit together and why. Read it before a change whose effects
  leave the file you are editing; update it in the same change when the design changes.
- `known-issues.md` is the bug and technical-debt log.

## Version

`Directory.Build.props` (`<Version>`) is the single source of truth: the assembly, the About
window and the status bar all read it. Bump it with every change that reaches the app:
patch for fixes, minor for a new or noticeably changed feature, major for a redesign or a change
that breaks settings or files.

## Building and testing

| Command | What it does |
|---|---|
| `build.bat` | Runs the tests, then publishes `VoiceRecorder.exe` (framework-dependent, single file) to the project folder. `build.bat self-contained` bundles the runtime. |
| `release.bat` | Publishes the current version as a GitHub release at `inhahe/DesktopVoiceRecorder`, tagged `v<Version>`, with `VoiceRecorder.exe` (.NET built in) and `VoiceRecorderNF.exe` (needs the .NET 10 Desktop Runtime). Refuses a version already released or tagged, or not above the latest release's, uncommitted tracked changes, and a branch whose head isn't the one on GitHub: bump, commit and push first. Tests and builds in a scratch worktree of that commit, so untracked files can't get in. `release.bat dry-run` does everything but publish and leaves the exes in `dist\`. |
| `dotnet test` | The tests. They use Windows' real AAC and WMA encoders, so they need Media Foundation. |
| `tools\MakeIcon` | `dotnet run` there regenerates `src\VoiceRecorder\Assets\VoiceRecorder.ico`. |

Set `VOICERECORDER_HOME` to a scratch folder when running the app for testing, so it doesn't touch
the real settings and log.

## Rules that are easy to break

- **The `Recorder` is single-threaded.** Everything from another thread reaches it through its
  `post` delegate. Don't call into it from capture or processing threads. The one exception is
  `PrepareTake`, which builds a take off the UI thread and touches none of the recorder's state;
  keep it that way (design.md, *Recording start flow*).
- **Every encoder call happens on the engine's processing thread**, start and finish included.
  Media Foundation's sink writer can't cross apartments; `RecorderApartmentTests` guards this.
- **A chosen input that is missing pauses and asks; it never falls back** to another device. See
  design.md, *A missing input asks*.
- **Prefer pure functions** (`InputDevices`, `FileNaming`, `FormatCapabilities`, …) for anything
  worth testing, and test them in `tests\VoiceRecorder.Tests`.
- **What an encoder accepts comes from the encoder.** Don't hardcode rate or bitrate lists for the
  Media Foundation formats; filter the enumeration (`MediaFoundationTypes.IsOffered`) and keep
  `Every_enumerated_mode_encodes` passing.
