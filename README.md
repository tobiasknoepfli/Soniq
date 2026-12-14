# Soniq

Audio device switcher, microphone tester and troubleshooter for Windows 10/11 (WPF, .NET 10).

## Features

**Switch.** Pick an output or input and it becomes the Windows default for all roles (apps and calls).

**Apps.** Gives an app its own speaker or microphone (e.g. Teams on the headset, music on the speakers), the same
per-app setting as the Windows volume mixer, which Windows remembers per app. Lists every app with an open audio
session, applies the choice to all of an app's processes (browsers), and *Reset all* returns every app to the
defaults. This uses Windows' internal `AudioPolicyConfig` factory (not a public API): if a Windows update changes
it, the tab says so instead of failing. Remote Desktop audio devices cannot be assigned per app.

**Mic test.** Every microphone and audio input in one list, including disabled and unplugged ones.
- *Test all inputs*: a 2-second check on each connected input to confirm it delivers real audio.
- *Voice test*: a 5-second recording that is analysed for level, noise floor, signal-to-noise, clipping, DC offset,
  dropouts, missing data and pure digital silence (the signature of a hardware mute or privacy block).
- *Play back*: hear the recording on the default output.
- *Live meter*: a running level meter.

**Speaker test.** Every speaker and headphone output, with volume, mute, layout and sample rate.
- *Quick check* / *Test all outputs*: plays a soft 1-second beep and captures the same device in loopback, which
  proves Windows really delivers audio to the driver (catches swallowing enhancements, hung drivers, exclusive locks).
- *Hear check*: plays three tones and listens with the default microphone, which proves sound physically comes out.
- *L / R channels*: plays each speaker on its own and names it with Windows' voice (pink noise if no voice is
  installed, a 50 Hz tone for the subwoofer); works for stereo, 5.1 and 7.1.
- *Sweep*: 20 Hz → 20 kHz in 10 seconds to hear the bass/treble range and find rattles.
- One-click fixes on the card: Unmute, Volume to 50%, Restart driver 🛡, Make default.

**Call check.** One button before a meeting, about 15 seconds, on your call (communications) devices or any you pick:
the speaker plays (loopback check, mute, volume), the microphone works end to end (the full troubleshooter including
a speech test; passes are folded into one line), and the microphone hears the speaker (acoustic check, with echo
advice for speakers and the right expectation for headphones). Ends with *Ready / Ready with warnings / Not ready*,
one-click fixes, *Fix all* and *Copy report*.

**Microphone mute.** A global shortcut (default Ctrl+Alt+M, changeable in ⚙ Settings) mutes every microphone at
the Windows level, so no app can hear you, whichever app has focus. A click-through "Microphone muted" badge sits
above the taskbar while muted; the tray icon and the title bar show the state too. Mics plugged in while muted are
muted as well, and mics you had muted yourself stay muted when you unmute. Soniq keeps running in the notification
area when its window is closed (optional) and can start with Windows (`--tray`). Only one instance runs at a time.

**Troubleshoot.** Checks the whole signal chain and offers a one-click fix for each problem it finds:

| Check | Automatic fix |
| --- | --- |
| Windows Audio / Audio Endpoint Builder services | Start/restart services 🛡 |
| Group Policy blocking the mic | (reported; only IT can change it) |
| Privacy: device, apps, desktop apps | Allow access (device-wide 🛡) |
| No/disabled microphones | Enable endpoints · Rescan hardware 🛡 |
| Device unplugged / Bluetooth not connected | Connect (Bluetooth) |
| Driver problem codes (10, 22, 43, …) | Restart/enable driver 🛡 |
| Bluetooth headset with mic profile missing/disabled | Reconnect · Enable mic |
| Muted / level too low | Unmute · Set level |
| Not default / not default for calls | Make default |
| Apps currently holding the mic | (listed) |
| Live signal: silence, too quiet, clipping | Restart driver 🛡 · Set level |

🛡 = asks for administrator permission (one UAC prompt). *Fix all* applies every fix and runs the checks again.
*Copy report* puts a text report on the clipboard.

**Bluetooth.** Lists paired Bluetooth audio devices with the state of each profile (stereo, hands-free mic).
- **Reconnect**: disconnects and reconnects the device automatically, then restores it as the default device if
  Windows moved the default elsewhere. It uses the driver-level `KSPROPSETID_BtAudio` one-shot
  disconnect/reconnect, the same mechanism as the *Connect* button in Windows Settings, so it needs no admin rights.
- **Connect / Disconnect**: the individual steps.
- **Hard reset 🛡**: a fallback that disables and re-enables the device's Bluetooth driver nodes.
- **Restart Bluetooth**: switches the radio off and on. **Turn on** appears when the radio is off.
- **Battery**: shown on the card when the headset reports it to Windows (`DEVPKEY_Bluetooth_Battery`).
- **Music quality**: switches the headset's hands-free (call) profile off, so no app can drop music to phone
  quality; the headset mic is unavailable until it is switched back. No admin rights needed.
- **Auto-reconnect** (⚙ Settings, on by default): a headset that drops by itself is reconnected, three tries over
  about a minute. Devices disconnected in Soniq, or while Bluetooth is off, are left alone.

## Build

```powershell
dotnet build Soniq.slnx
dotnet publish Soniq\Soniq.csproj -c Release -r win-x64 --self-contained false -o publish
makensis installer\Soniq.nsi        # -> installer\Soniq-Setup.exe
```

Requires the .NET 10 SDK; the installer checks for the .NET 10 Desktop Runtime.

## History

Soniq 1.0 (June 2026) was a quick switcher that called NirSoft SoundVolumeView to set defaults. Its source was
never pushed, so version 2.0 was rebuilt from the 1.0 installer. Version 2.0 sets defaults through the native
`IPolicyConfig` API and no longer ships SoundVolumeView.
