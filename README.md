# AirMirror — AirPlay receiver for Windows

Turns a Windows PC into an AirPlay receiver: the iPhone screen appears **in an
iPhone-shaped window** (not full screen), with the sound on the PC's speakers or headset.

How to use it: iPhone → Control Center → **Screen Mirroring** → pick the PC.
No app to install on the iPhone. No control of the iPhone from the PC.

_French version: [README.fr.md](README.fr.md)._

---

## 1. Architecture decision (and why)

### What AirPlay actually requires

AirPlay screen mirroring is not a plain RTSP + H.264 stream:

| Brick | Role | Difficulty |
|---|---|---|
| mDNS/DNS-SD (`_airplay._tcp`, `_raop._tcp`) | make the PC show up in the iPhone list | doable |
| `/info`, `SETUP`, `RECORD`, `/stream` | session negotiation | doable (binary plists) |
| **FairPlay (fp-setup + SAP)** | AES session key exchange | **keys come from reverse engineering** |
| AES-CTR encrypted H.264 | the video itself | needs those keys |
| AAC + NTP | audio + lip sync | doable |

FairPlay is the blocker: without the session keys the received video cannot be decrypted.
Those keys are not public; they come from the `playfair` library (reverse engineered),
used by every free receiver (RPiPlay, UxPlay, shairport-sync, airplay2-receiver).
Rewriting that part "cleanly" is not possible without an Apple partnership.

### Chosen design

```
┌──────────────────────────────┐
│ AirMirror (WPF / .NET)       │  UI, volume, mirror window, firewall
│  MainWindow / Services       │
└──────────────┬───────────────┘
               │ child process (arguments + logs)
┌──────────────▼───────────────┐
│ uxplay.exe  (AirPlay engine) │  mDNS, FairPlay, H.264/AAC, GStreamer
│  GStreamer : d3d11videosink  │  → native video window (the one we resize)
│              wasapisink      │  → Windows default audio device
└──────────────────────────────┘
```

* **Engine**: [UxPlay](https://github.com/FDH2/UxPlay) (GPLv3), the only maintained
  AirPlay *mirroring* implementation that works with recent iOS. AirMirror pins a revision of UxPlay 1.74 with a built-in mDNS responder, so Apple's Bonjour SDK is optional. [Build script](scripts/build-engine.sh)
* **Application**: WPF/.NET, zero NuGet dependencies, adding what the engine does not do:
  a modern UI, volume control, the "iPhone" window shape, full screen on demand,
  disconnect, firewall rule, connection status.

### What the protocol does not allow (and is therefore assumed)

AirPlay is **one-way**: the iPhone sends picture + sound, the receiver cannot drive the
phone (no mouse, no keyboard, no content change). The requests "do not control the iPhone /
install nothing on the iPhone" are therefore respected by nature — that is not a
limitation of this app but of the protocol.

---

## 2. Licensing and Apple restrictions — read before distributing anything

* **AirPlay is not a public protocol.** Apple publishes no reception specification;
  official receivers (AirServer, Reflector, TVs, speakers) go through the **MFi** program,
  with an authentication chip and the **MFi-SAP** key exchange (AES-128, ECDH Curve25519,
  RSA signature by the chip).
  Source: [Apple — Verifying accessories](https://support.apple.com/guide/security/verifying-accessories-sec70a4f377d/web).
* **UxPlay is GPLv3.** The engine uses `playfair`, a GPL library whose own README says:
  *"The legal status of that library is unclear"*.
* **Practical consequence**:
  * **personal / experimental** use: that is the scope of this project;
  * **redistributing** the app with the engine ⇒ the whole must stay GPLv3, sources
    included (copyleft), and the risk tied to the FairPlay constants (Apple copyright /
    DMCA §1201) remains;
  * **commercial product** ⇒ get an MFi licence or a licensed reception SDK (AirServer,
    etc.). This project is not a substitute for an Apple licence.

Nothing in this repository bypasses a content DRM: protected videos (Apple TV, Netflix…)
show up black, as on any uncertified receiver.

---

## 3. Installation

### Requirements

* Windows 10/11 64-bit.
* iPhone and PC on **the same Wi-Fi network** (the Windows network profile should be
  "Private").
* Nothing else: the package brings the .NET runtime, the AirPlay engine, GStreamer and the
  plugins it needs. No MSYS2, no .NET install, no developer mode.

### a) Install the release (recommended)

Download `AirMirror-Setup.msi` from the Releases page and **double-click it**:

1. *Next* → accept the license → *Install* → *Finish*.
2. Nothing is asked: the MSI installs **per user** (no administrator prompt, no UAC) into
   `%LOCALAPPDATA%\AirMirror`.
3. It creates a **Start menu** shortcut and a **desktop** shortcut, both named *AirMirror*.
4. On the first launch, click **"Allow through Windows Firewall"** once (see §3 d). This is
   the only action left, and it does ask for UAC, because firewall rules are machine-wide.

To remove it: *Settings → Apps → Installed apps → AirMirror → Uninstall* (or
`msiexec /x AirMirror-Setup.msi`). The shortcuts and the program folder go away; the settings
in `%APPDATA%\AirMirror` are kept on purpose so a reinstall finds your quality profile again.

### b) Build the AirPlay engine (only when building from source)

Building the app requires the .NET 11 SDK.

1. Install MSYS2: `winget install MSYS2.MSYS2` (default path `C:\msys64`).
2. Open an **MSYS2 UCRT64** terminal and run, from the repository root:

   ```bash
   bash scripts/build-engine.sh
   bash scripts/bundle-engine.sh
   ```

   The very first run may close the terminal (update of `msys2-runtime`): **run the script
   again**. At the end, `engine\` holds `uxplay.exe`, the 143 DLLs and the 43 GStreamer
   plugins the app needs — that folder is what makes the install self-sufficient, so it is
   git-ignored (188 MB) and only ships in the Release assets.

### c) Run or package the application

```bash
dotnet run --project src/AirMirror/AirMirror.csproj
```

or the published build:

```bash
# Self-contained exe (nothing to install on the target machine)
dotnet publish src/AirMirror/AirMirror.csproj -c Release -r win-x64 --self-contained true -o dist

# The engine folder must ship next to the exe: the app looks for it in dist\engine\.
cp -r engine dist/engine

# Optional portable archive, if a no-installer download is wanted (dist/ is git-ignored)
powershell -NoProfile -Command "Compress-Archive -Path 'dist\*' -DestinationPath 'dist-AirMirror-win-x64.zip' -Force"

# Installer for a GitHub Release (WiX v5 as a dotnet tool, no admin)
dotnet tool install --global wix --version 5.*
wix extension add WixToolset.UI.wixext/5.0.2
wix build installer/AirMirror.wxs -o dist-AirMirror-Setup.msi -arch x64 -ext WixToolset.UI.wixext
```

Do not use `-p:PublishSingleFile=true`: WPF published as a single file fails at startup
(`BadImageFormatException` on `DirectWriteForwarder.dll`). Current sizes: `dist\` ~326 MB
(453 files, ~325 MB once installed), MSI ~114 MB.

### d) Allow it through the firewall

In the app: **"Allow through Windows Firewall"** button (asks for UAC) — creates an inbound
rule for `uxplay.exe` on **all profiles** (`Any`). That is deliberate: Windows very often
classifies a home Wi-Fi as "Public", and a rule limited to the Private profile would then
have no effect. Without that rule, the iPhone will not see the PC.

### e) First connection, step by step

1. **One receiver at a time.** Close any leftover `uxplay.exe` (another PC started by hand,
   an old instance): two engines with the same MAC address fight over the mDNS
   announcement and can block discovery.
2. **Start the app** and read the first lines of the log:

      ```
   Engine started: …\engine\uxplay.exe (name "Mon-PC", ports 47100-47102, 1920x1080 @ 60 fps, decoder d3d11h264dec)
   Network check: TCP 47101 ✓ • mDNS (UDP 5353) ✓
   ```

   The `Engine started` line gives the **actual frame rate** requested from the iPhone: if
   it says `30 fps`, the active profile is "Balanced" (or "Eco") — pick "Fluid" for 60 fps.
   The `Network check` line is the key point: with `mDNS (UDP 5353) ✗`, the PC is **not**
   discoverable, even if everything else runs.
3. **App status**: "Ready — waiting for the iPhone" (indicator lit).
4. **Same network**: iPhone and PC on the same Wi-Fi, without client isolation (the box's
   "AP isolation" / "guest network" option turned off).
5. **iPhone**: Control Center → **Screen Mirroring** → the PC name (the machine name by
   default, editable in the app).
6. **What should appear when it works**: `raop_rtp_mirror starting mirroring` (the iPhone
   is streaming), then `Client connected: mirror window found.` and
   `iPhone-shaped mirror window (…)` — the 9:19.5 window opens in the middle of the screen.

#### Reading the log

The log mixes lines from the app (English) and from the UxPlay engine (its own wording).

| Log line | Meaning / action |
|---|---|
| `mDNS unavailable (port 5353 already taken by …): restarting the engine (1/2)` | the app saw the engine did not get the mDNS port and restarts it (2 attempts). If both fail, close the software named on the line (browser/editor with mDNS, Apple tools) and restart reception |
| `Network check: … mDNS (UDP 5353) ✗` | the engine runs without mDNS: the PC is invisible to the iPhone. Check with `netstat -ano \| findstr 5353` that 5353 is listed for the engine PID |
| `Network check: TCP 47101 ✗` | the engine is not listening: port taken or engine stuck — restart the app |
| `raop_rtp_mirror starting mirroring` | the iPhone is streaming: everything is correct on the receiving side |
| `raop_rtp_mirror tcp socket was closed by client` | the iPhone disconnected (lock, network loss) — normal, a new connection is enough |
| `409 Conflict: Server is connected to another client` / `rejecting new connection request from …` | another device is already connected: "Disconnect" button, then retry |
| `Client Authentication Failure (client proof not validated)` | FairPlay pairing refused: restart reception and retry from the iPhone |
| `ignoring AirPlay video streaming request (use option -hls …)` | HLS video request (TV/video apps), unrelated to screen mirroring |
| `The videosink "…" failed, retrying with autovideosink` | the sink/decoder does not exist in this GStreamer; the DXVA settings come back on the next start |
| `The engine stopped.` | engine killed or crashed; "Start receiving" |
| no line after `Initialized server socket(s)` | exactly the case flagged by `Network check … ✗` |

### f) On another PC: unsigned exe, SmartScreen, antivirus

The exe is **not signed** (a code-signing certificate costs ~$300/year). There is nothing
to disable on most PCs, but here is what may require an action:

| Situation | What is displayed | What to do |
|---|---|---|
| Download through a browser (SmartScreen) | "Windows protected your PC" | *More info* → *Run anyway* |
| File flagged as coming from the Internet | — | `Unblock-File .\AirMirror.exe` (PowerShell) or Properties → *Unblock* |
| **Smart App Control** enabled (recent Windows 11) | "This app can't run" | there is no "run anyway" button: Smart App Control has to be turned off (Settings → Privacy & security → Windows Security → App & browser control). It is **permanent**: it cannot be re-enabled without reinstalling Windows. Current state: `reg query "HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy" /v VerifiedAndReputablePolicyState` (0 = off, 1 = on) |
| Firewall rule to create | UAC | elevation asked by the "Allow through Windows Firewall" button, or *Allow access* on the Windows prompt at first launch |
| Defender / third-party antivirus | possible false positive (unsigned, 326 MB install) | add an exclusion, or rebuild from source (§3 b + §3 c) |

Nothing else is needed: no developer mode, no Windows feature to add (neither "File
receiving" nor Miracast), and neither .NET nor GStreamer has to be installed — everything
ships with the package. On the development PC, Smart App Control is 0: no setting to touch.

---

## 4. Features

| Request | Implementation |
|---|---|
| AirPlay reception from an iPhone | UxPlay engine (AirPlay 2 mirror) |
| Real-time 1080p video | `-s 1920x1080 -fps 60`, H.264 hardware decoding forced to DXVA (`-vd d3d11h264dec`) |
| Real-time sound | `-as wasapisink` → default speakers/headset |
| Wi-Fi-appropriate smoothness | quality profiles (automatic or manual) driving frame rate + resolution, see §4.1 |
| Latency measurement | "Measure" button: RTT, jitter, loss and link rate, with a recommended profile |
| Low latency | frame timed by timestamp by default; "Minimum latency" checkbox = `-vsync no` |
| Automatic detection | UxPlay's built-in mDNS + fixed ports + firewall rule |
| Disconnect button | ends the session (engine restart, the iPhone goes back to "not connected") |
| Full screen | dedicated button (Win32 `WS_POPUP` on the current monitor), **never by default** |
| Volume | Core Audio API (`IAudioEndpointVolume`) on the default output device |
| Window "like the iPhone mirror" | native window whose **client area** (where the video shows) is exactly **9:19.5**, ~85 % of screen height, centered, movable; the shape is **reapplied** if GStreamer resizes its window (first frame, rotation) |
| Modern UI | WPF, dark theme, no external dependency |
| No control of the iPhone | not supported by the protocol, so absent by construction |

### 4.1 Smoothness: frame rate, resolution and latency measurement

AirPlay only sends what the receiver asks for: `-fps` and `-s` set the maximum frame rate
and resolution, hence the H.264 bitrate. Too high for the Wi-Fi → dropped frames and
stutter; too low → soft picture.

Available profiles ("VIDEO QUALITY" list):

| Profile | Setting | Use |
|---|---|---|
| Automatic | chosen by the network measurement | default after selection |
| Fluid | 1920x1080 @ 60 fps | Wi-Fi 5/6 close to the box (measured here: 865 Mbit/s, 1 ms) |
| Responsive | 1280x720 @ 60 fps | average link, keeps motion smooth |
| Balanced | 1920x1080 @ 30 fps | average link, keeps still detail |
| Eco | 1280x720 @ 30 fps | weak Wi-Fi, losses or high jitter |

The measurement ("Measure") sends 8 pings to the iPhone when a session is open (address
read from the engine's TCP table), otherwise to the gateway, and reads the negotiated rate
of the interface Windows uses to reach that address. Automatic choice rule:

* loss ≥ 3 %, jitter ≥ 30 ms, RTT ≥ 80 ms or link < 40 Mbit/s → **Eco**;
* loss > 0, jitter ≥ 18 ms, RTT ≥ 40 ms or link < 200 Mbit/s → **Responsive**;
* jitter ≥ 10 ms, RTT ≥ 20 ms or link < 450 Mbit/s → **Balanced**;
* otherwise → **Fluid**.

A profile change restarts the engine. During mirroring, AirMirror waits for the
session to end before restarting. The **Disconnect** button applies the change immediately.

Decoding: `decodebin` (UxPlay's default) picks `d3d12h264dec` (rank 258), which UxPlay's
docs advise against on some NVIDIA cards. The app forces `d3d11h264dec` (rank 257, DXVA)
when the `libgstd3d11.dll` plugin is present, and falls back to `decodebin` on failure.

## 5. Advanced settings

Enter a password or device IDs in the app, then select **Apply access settings**.
Enable **Only allow listed devices** to enforce the list. AirMirror uses a separate
UxPlay startup configuration so the list comes from the app settings. Applying a change
restarts a running receiver and ends the current session. If the settings file
cannot be read, review and apply the access settings before selecting **Start
receiving**. Recovery keeps a copy of the previous file beside the new one.

`%APPDATA%\AirMirror\settings.json`:

```json
{
  "DeviceName": "Mon-PC",
  "Port": 47100,
  "EnginePath": "",
  "VideoSink": "d3d11videosink force-aspect-ratio=true",
  "AudioSink": "wasapisink",
  "Resolution": "1920x1080",
  "Fps": 60,
  "Quality": "",
  "AutoProfile": "fluid",
  "VideoDecoder": "",
  "LowLatency": false,
  "KeepMirrorOnTop": false,
  "FitIPhoneWindow": true
}
```

* `Quality`: `"auto"` (network measurement), `"fluid"`, `"minimal"`, `"balanced"`,
  `"eco"`, or empty to use `Resolution`/`Fps` as-is.
* `AutoProfile`: last profile chosen by the automatic measurement.
* `VideoDecoder`: empty = `d3d11h264dec` if available, otherwise `decodebin`; force
  `"avdec_h264"` for software decoding (only useful with a broken driver).
* `LowLatency`: `true` = `-vsync no` (minimum latency, network jitter is no longer
  smoothed); `false` = frame timed by timestamp, smoother.
* `EnginePath`: explicit path to `uxplay.exe` (otherwise automatic search: `engine\`,
  `C:\msys64\ucrt64\bin`, `PATH`).
* `AudioSink`: to send sound to a device **other** than the default one, use
  `"wasapisink device=\"{guid}\""` (GUID given by `gst-device-monitor-1.0 Audio`).
* `VideoSink`: `d3d11videosink force-aspect-ratio=true` (recommended: picture never
  distorted); the app falls back to `autovideosink` if the sink or the option is missing.
* `Port`: 3 consecutive TCP ports + 3 UDP ports, useful when a firewall is involved.

## 6. Troubleshooting

| Symptom | Cause / solution |
|---|---|
| The PC does not appear on the iPhone | firewall (dedicated button), Public network profile, different Wi-Fi, or client isolation enabled on the box |
| The PC appears then disappears | mDNS UDP 5353 blocked, or conflicting Bonjour/mDNS: try `uxplay -d` in a console |
| Frozen picture, sound OK | video TCP stream interrupted (unstable Wi-Fi); the engine resets after 5 NTP timeouts |
| No sound | `wasapisink` missing → set `"AudioSink": "directsoundsink"` |
| Black screen on Apple TV/Netflix content | DRM, not supported |
| Window too large / unwanted full screen | untick "Full screen" if enabled, or `FitIPhoneWindow: true` |
| Stuttering | run "Measure" then pick the recommended profile (e.g. "Responsive" 720p60) |
| Smooth but lagging (~0.2 s) | tick "Minimum latency" (`-vsync no`) |

## 7. Checks performed

* `dotnet build`: **0 warnings, 0 errors**.
* `AirMirror.exe --selftest`: **12/12 OK** (English report, exit code = number of failures)
  — persisted settings, engine arguments,
  `uxplay.exe` located (`engine\uxplay.exe`), GStreamer DLLs located (next to the engine,
  or `C:\msys64\ucrt64\bin` as a fallback), default audio device, volume read/write (67 %
  read then written back), Win32 window enumeration, network latency measurement, engine
  port check, and
  per-process port check (the local listener is seen for the right PID, not for another).
* **Engine built** from UxPlay 1.74 sources (`scripts/build-engine.sh`, output
  `UxPlay version 1.74`), then started alone: it announces its services over **mDNS** (UDP
  socket 5353 owned by `uxplay.exe`) and listens on AirPlay control port **TCP 47101** —
  exactly what makes the PC visible in "Screen Mirroring".
* **Integration**: on startup the app does launch `uxplay.exe` automatically (verified:
  child process + port 47101 listening) and captures its log.
* **Network measurement**: `192.168.1.254: avg 1 ms, jitter 0.3 ms, loss 0 %, link
  865 Mbit/s → 1920x1080 @ 60 fps`.
* **Video pipeline latency** measured with the GStreamer `latency` tracer on UxPlay's exact
  chain (`h264parse ! decoder ! videoconvert ! videoscale ! d3d11videosink`, 1080p,
  120 frames):

  | Chain | Average | p95 | Max |
  |---|---|---|---|
  | `d3d11h264dec` (DXVA) | **2.2 ms** | 4.0 ms | 30 ms (first frame) |
  | `avdec_h264` (software) | 86.6 ms | 224 ms | 238 ms |
  | `d3d11h264dec` + `queue` (as in UxPlay) | 11.1 ms | 47.6 ms | 56.6 ms |

  UxPlay's `queue` only adds waiting when rendering cannot keep up: that is the sign of a
  decoder that is too slow (hence the forced hardware decoding). At 720p DXVA rendering
  drops to 1.2 ms on average.
* **Bench without an iPhone** (`build/livetest/`, disposable, rebuilt on demand): UxPlay's
  exact GStreamer chain replayed with an H.264 stream the size of an iPhone screen
  (`videotestsrc` 1170x2532@60 → `mfh264enc` → `h264parse` → `d3d11h264dec` →
  `videoconvert` → `videoscale` → `d3d11videosink force-aspect-ratio=true sync=true`):
  **786 frames in 14 s (~60 fps), no frame lost, no negotiation error**.
* **Window frame measured** on the real `d3d11videosink` window: the Windows frame is
  **39 px** at the top and 8 px on each side at 100 % — not 31 px as assumed. Fixed: the
  frame is now **measured on the window itself** (`GetWindowRect` − `GetClientRect`)
  instead of being hard-coded, and the computation uses the client area. Verified with
  `SetWindowPos` on that window during a stream: `client=546x1183`, ratio
  **0.4615 = 9/19.5**, still stable 4 s later (the sink does not take the size back).
* **Sound**: UxPlay's audio chain (`audioconvert ! audioresample quality=10 ! level !
  wasapisink sync=true`) starts and ends without error on the default device
  (`wasapisink`, `faad`, `avdec_aac` all present). The output device is tracked by
  identifier: plugging a headset mid-session does redirect the volume.
* **Engine fallback fixed**: `autovideosink` + `decodebin` are no longer kept for the whole
  session after a startup incident; the intended DXVA settings come back on the next start.
* **Startup diagnostics**: 2.5 s after starting the engine, the app checks by PID that it
  really owns its sockets (TCP 47100-47102 and **UDP 5353 / mDNS**) and writes
  `Network check: … ✓/✗` in the log. Reason: an engine was observed on this machine
  alive and listening without an mDNS socket — invisible to the iPhone, with no error
  message. The per-process distinction is covered by the self-test.
* **Firewall rule**: the app now creates a rule for **all profiles** (`Any`). The test
  Wi-Fi is classified "Public" by Windows: a rule limited to the Private profile would have
  allowed nothing.
* **Published build**: `dotnet publish -c Release -r win-x64 --self-contained true` starts
  from `dist\`, picks up `dist\engine\uxplay.exe`, and its log shows
  `Network check: TCP 47101 ✓ • mDNS (UDP 5353) ✓`. (Single-file publish is not usable,
  see §3 c.)
* **Self-sufficient engine**: with the GStreamer runtime bundled (§3 b), a run from a folder
  copied elsewhere loads **187 modules from that folder and 0 from `C:\msys64`** (44
  plugins), and the ports listen normally: the target PC needs no MSYS2 at all.
* **Installer**: `AirMirror-Setup.msi` (WiX, per user, 120 MB) installed silently
  (`msiexec /i … /qn`, exit 0) into `%LOCALAPPDATA%\AirMirror`, created both shortcuts, and
  the installed app started with the same self-sufficient engine. Uninstall
  (`msiexec /x … /qn`, exit 0) removed the folder, both shortcuts and the registry keys.
* **Real iPhone connection**: an iPhone (iPhone17,3, `AirPlay/1005.13.1`) discovered the PC
  and mirrored to it — `connection request from … (iPhone17,3) with deviceID = …`, then
  `raop_rtp_mirror starting mirroring`, `codec is h264: geometry is (w,h)=(498,1080)` and
  `encoderCurrentFPS = 60` in the iPhone's stream statistics. The mirror window came up at
  **544x1183** (9:19.5 client area) and the app logged `Client connected: mirror window
  found.` / `iPhone-shaped mirror window (544x1183).`
* **Not verified**: end-to-end latency (glass-to-glass) with a real iPhone, the visual
  effect of each profile under load, and how the frame behaves on a display with scaling
  > 100 % (it is measured there, so tracked, but not tested).

See §2 for the licensing limits before distributing anything.
