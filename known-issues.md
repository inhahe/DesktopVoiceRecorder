# Known issues and technical debt

## An M4A cut off by a crash loses more than WAV or Opus

An `.m4a` is recorded as fragmented MP4, so one cut off by a crash plays (see design.md, *A take
keeps what it captured*), but Media Foundation hands the fragments to the file in bursts and
can't be asked to flush them, so it loses the last two or three seconds, against at most one for
WAV and Opus. Nor is it flushed to the disk itself, so a power cut can lose more than a crash.

A take that did finish is rewritten as a plain MP4. Should that fail (not enough free space for the
copy, a drive that stops taking writes, a copy shorter than what was recorded, or Media Foundation
not finishing within the time limit), the take stays fragmented. So does a take Windows ended by
logging off or shutting down, or that was stopped by the app exiting: the rewrite is skipped when
something waits on it. Media Foundation and ffmpeg-based players read that; a player that only
reads plain MP4 wouldn't, and none such was at hand to try. The log names the file.

A cut-off fragmented file shows its length in the list (read from its fragments).

## A WMA cut off by a crash loses a few seconds

Media Foundation's WMA writer holds the audio back as well: a 6 s take released without being
finished left 2.5 to 3.8 s on disk (measured at 16 to 48 kHz), and a take shorter than about 2.5 s
left nothing. What is there is whole packets, which play. The header still holds what was written
at the start: no length, and the broadcast flag, so Media Foundation reports the file as 0 long
and can't seek in it. The app reads its length from the last packet (`AsfPackets`) and plays it
through a corrected header in memory, so the list, the player and seeking all work. Left as it
is, the file shows as 0:00 in other players, and those built on Media Foundation can't seek in
it; the list marks it, and **Repair** writes it whole (see design.md, *Repairing an unfinished
recording*).

## HE-AAC isn't offered

Windows' AAC encoder can write HE-AAC and HE-AAC v2 at low bitrates, but Windows' own decoder plays
those files at half their sample rate without the high band (HE-AAC v2 as mono): measured on
Windows 11 by encoding each type and reading it back. So M4A offers AAC-LC only. For small speech
files, Opus at 16–24 kbps is better anyway.

## Rates above the device's own are upsampled, not captured, unless Exclusive

Shared-mode capture runs at the device's Default Format (Sound settings). Asking for 96 kHz from a
device running at 48 kHz gives a 96 kHz file with nothing above 24 kHz in it; the panel warns
about exactly this, and, when the hardware itself supports the rate, says to raise the device's
format in Sound settings or to use Exclusive, which captures at the hardware's rate directly.

Exclusive has its own limits:

- It tries 24-bit, 32-bit (also with 24 valid bits) and 16-bit integers and 32-bit float. A device
  whose hardware takes only other layouts is recorded shared, the window saying its hardware
  doesn't run at the rate. Only 16-bit has been tried on hardware.
- It takes the microphone only when no other app is capturing from it (checked through the
  device's audio sessions), since Windows by default lets an exclusive stream cut off shared ones:
  measured, a shared recording in another instance of this app paused with "being used
  exclusively by another app" and stayed paused. An app that opens the microphone *after* an
  exclusive take started can't, until it ends.
- Windows' microphone level doesn't apply: on the test webcam a take came out about 11 dB louder
  than in shared mode, the level in Sound settings being applied by Windows' engine.
- Only the webcam microphone has been tried (16, 24, 32 and 48 kHz natively, 16-bit mono).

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
- The notification-area menu on a second monitor whose display scale differs from the main
  window's. The shell's point is converted with the window's scale; on a 4K screen at one scale the
  menu opens exactly at the icon, but a mixed-scale setup hasn't been tried.
- The system-wide shortcuts pressed on a real keyboard. They were exercised by posting the message
  Windows sends for them, and a taken combination by holding it from another process first.

## Settings are written on the UI thread

`MainViewModel.Save` writes `settings.json` (`SettingsStore.Save`: a temporary file, then a move)
on the UI thread: when the input changes, a take starts, Settings is applied, the window closes,
and a second after the gain or the next-recording panel stops changing. Everything else that can
wait on a drive runs off that thread (design.md, *Threads*), because a share that has dropped
takes the OS's timeout, tens of seconds. `%APPDATA%` is normally local, so this only bites where
it is redirected to a server (roaming profiles with folder redirection): there the window would
freeze for the timeout while the server is unreachable.

The fix: serialize on the UI thread (a snapshot, so nothing races the settings object), and hand
the text to one background writer that keeps only the latest; exit (`Dispose`, the session
ending) waits for the pending write. A failure is logged, as now.

## The storage estimate is approximate

Free space divided by bytes per second: exact for WAV, nominal for the lossy formats (container
overhead and VBR ignored).

## The recordings list shows the save folder only

Not its subfolders, and not files in other folders. Recordings made into an earlier folder are
listed again by choosing that folder.

Paths are compared ignoring case throughout, as Windows does by default. In a folder with case
sensitivity turned on (`fsutil file setCaseSensitiveInfo`, usually for WSL), two recordings whose
names differ only in case are listed as one.

## What the player can't play

The player reads WAV and Ogg Opus itself and everything else through Media Foundation, so it plays
what Windows can: not Ogg Vorbis (`.ogg` files that aren't Opus) on a stock install, and not Opus
with more than two channels (this app records one or two). It says why in the player bar. It plays
to Windows' default output device, following it when it changes; there is no choice of device.

A damaged Ogg page is skipped; the audio after it plays a page's length early and the player's
clock runs that much short, since the reader keeps time by what it decoded rather than by the
pages' granule positions.
