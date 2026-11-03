# Known issues and technical debt

## An M4A cut off before it is finished won't play

MP4 writes its index (`moov`) at the end, so an `.m4a` whose recording never reaches `Finish`
(the process killed, the PC losing power) has no index and won't play without a repair tool. The
app finishes the file in every case it gets the chance to: Stop, an error, low disk space, Windows
logging off or shutting down, the window closing, an unhandled exception. WAV and Opus survive the
cases it doesn't get (see design.md, *A take keeps what it captured*); for long recordings where
that matters, use one of them.

The proper fix would be fragmented MP4 (`MFTranscodeContainerType_FMPEG4`), which writes a
playable fragment at a time. Not tried yet: it needs checking that Windows' own player, and others,
read fragmented `.m4a` files.

## HE-AAC isn't offered

Windows' AAC encoder can write HE-AAC and HE-AAC v2 at low bitrates, but Windows' own decoder plays
those files at half their sample rate without the high band (HE-AAC v2 as mono): measured on
Windows 11 by encoding each type and reading it back. So M4A offers AAC-LC only. For small speech
files, Opus at 16–24 kbps is better anyway.

## Rates above the device's own are upsampled, not captured

Shared-mode capture runs at the device's Default Format (Sound settings). Asking for 96 kHz from a
device running at 48 kHz gives a 96 kHz file with nothing above 24 kHz in it; the panel warns
about exactly this, and, when the hardware itself supports the rate, says to raise the device's
format in Sound settings. The app doesn't open devices in exclusive mode, which could capture at
the hardware's rate directly but would lock every other app out of the microphone for the length
of the recording.

## Processing modes depend on the driver

- **Raw** is only requested of a device that declares raw support, and what "raw" means is up to
  the driver: some always-on processing (in the hardware, or the driver's own) can remain. There is
  no API to check what is actually applied.
- **Voice processing** asks for the communications category. What that does depends on the driver
  and the Windows version (Windows 11 adds Voice Clarity on some devices); on some it does nothing.
  The webcam mic used in testing did suppress room noise in this mode.

## A device that comes back with the same name is taken to be the same device

A chosen input is matched by endpoint ID, then by its friendly name, so the same USB mic on another
port is found again. A *different* device with exactly the same name (a second unit of the same
model, once the first is unplugged) is also accepted. Windows numbers duplicates ("2- …") while
both are attached, so this only arises when one replaces the other.

## Not verified on hardware

Verified on a Logitech C615 webcam microphone (USB, Windows 11): recording in every format and
processing mode, pause and resume, the missing-input prompt (with a remembered device that wasn't
attached), and a device lost mid-recording and recovered (the endpoint disabled and re-enabled
through Windows' policy interface, which looks to the app exactly like an unplug). Not covered:

- A USB device physically unplugged and replugged into another port mid-recording.
- A device reconfigured mid-recording (a new Default Format in Sound settings). The recorder
  reopens a stream that dies while its device is still listed; that path is covered by the unit
  tests, not by hardware.
- Sleep or hibernation during a recording. The stream is expected to die on resume and be reopened
  the same way.
- Bluetooth headsets, whose capture endpoint appears and disappears with the hands-free profile.
- More than one capture device, and devices whose drivers refuse exclusive-mode probing.

## A save folder on a dropped network share can still freeze the window when used

What runs by itself (the free-space checks, the folder listing, the name preview, the live take's
size) happens off the UI thread, so a share that drops doesn't freeze the window. What the user starts still touches the
folder on the UI thread and waits out Windows' timeout (tens of seconds) before reporting the
error: Record (creating the folder and reserving the file), choosing a folder (the test write),
Open folder, renaming a recording, and setting up the folder's watcher when the folder changes. A
take can't be written there anyway, so the cost is a wait rather than a lost recording.

The proper fix is to make those actions asynchronous, with the window showing that it is waiting
(Record especially, which would then need a "Starting…" state the recorder doesn't have).

## The storage estimate is approximate

Free space divided by bytes per second: exact for WAV, nominal for the lossy formats (container
overhead and VBR ignored).

## The recordings list shows the save folder only

Not its subfolders, and not files in other folders. Recordings made into an earlier folder are
listed again by choosing that folder.

Paths are compared ignoring case throughout, as Windows does by default. In a folder with case
sensitivity turned on (`fsutil file setCaseSensitiveInfo`, usually for WSL), two recordings whose
names differ only in case are listed as one.

## No in-app playback

Opening a recording plays it in the app Windows associates with its type. An Opus file needs a
player that reads Ogg Opus: on the PC used for testing, Windows' own Media Foundation couldn't open
`.opus` files at all, so it depends on what is installed (VLC, foobar2000, mpv and web browsers all
play them). An in-app player would remove that dependency; the Opus decoder is already bundled.
