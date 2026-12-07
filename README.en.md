# ScreenLink — Windows → Android tablet as a second screen

[中文](README.md) | **English**

Mirror a Windows window/desktop to an Android tablet in real time and use the tablet as a
second screen. Touches on the tablet are sent back to Windows, so tapping on the tablet is
the same as tapping on Windows.

```
Windows side (service + session agent)        USB (ADB tunnel)        Android side (Kotlin)
┌──────────────────────────────┐          ┌─────────────────┐        ┌────────────────────┐
│ ScreenLink.Service (Session 0)│          │                 │        │  TCP server :5000  │
│  · daemon / logs / autostart  │          │                 │        │   ↓                │
│   ↓ CreateProcessAsUser      │          │                 │        │ MediaCodec H.264  │
│ ScreenLink.Agent (user session)│         │                 │        │   ↓                │
│  · capture GDI/PrintWindow    │  ──TCP──▶ │  adb forward    │ ──TCP──▶ │  SurfaceView      │
│  · BGRA→NV12                 │          │                 │        │   ↓                │
│  · Media Foundation H.264     │          │                 │        │ touch → Windows    │
└──────────────────────────────┘          └─────────────────┘        └────────────────────┘
```

## Why two processes: service + agent

A Windows service runs in **Session 0**, which is isolated from the user's interactive
desktop. Measured:

| Environment | Window station | Screen DC capture | Enumerate windows |
|---|---|---|---|
| Interactive session (Session 1+) | `WinSta0` | ✅ | ✅ |
| Session 0 (service) | `Service-0x0-xxxx$` | ❌ fails | ❌ 0 windows |

So the architecture is split in two layers:

- **ScreenLink.Service** (Session 0, runs as SYSTEM, always on)
  Loads configuration, writes logs, watches user logon state, and uses
  `CreateProcessAsUser` to launch the agent into the interactive session;
  restarts the agent with backoff if it crashes.
- **ScreenLink.Agent** (interactive session, runs as the user, no UI)
  Does the real work: capture → encode → stream over the ADB tunnel, and inject the
  touch events coming back from the tablet.

> When starting a process across sessions, `STARTUPINFO.lpDesktop` **must be left empty**.
> Naming any desktop makes the process die instantly with
> `0xC0000142 (STATUS_DLL_INIT_FAILED)`; leaving it empty lets Windows put the process on
> the session's own `WinSta0\Default`, which is exactly what we want.

## Repository layout

```
docs/
  PROTOCOL.md            wire protocol between the two ends (the only contract)
  MF-ENCODER-NOTES.md    Media Foundation encoder pitfalls (important)
  SERVICE-ARCHITECTURE.md service architecture: Session 0 limits, cross-session launch
  PERFORMANCE.md         measured performance/latency (per-stage cost, capture comparison)
windows/
  ScreenLink.Windows.Core/     core library: protocol, capture, encoding, transport, config
  ScreenLink.Service/          Windows service host (Session 0)
  ScreenLink.Agent/            session agent (interactive session, does the work)
  ScreenLink.Windows/          WPF main program (the GUI version, optional)
  MfTest/                      encoder / capture / end-to-end self-test tool
  publish/                     publish output (includes adb.exe)
android/                       Android side (Kotlin)
tools/
  install-service.ps1    install as a Windows service (administrator)
  uninstall-service.ps1  uninstall the service
  gen-mf-interop.ps1     generate COM interop from mingw headers
  mock-android.js        mock Android side, for integration testing
```

## Quick start (recommended: install as a service, zero interaction)

### 1. Build + install

```powershell
# PowerShell with administrator rights
powershell -ExecutionPolicy Bypass -File tools\install-service.ps1
```

The script:

1. Publishes `ScreenLink.Service` and `ScreenLink.Agent` to `C:\Program Files\ScreenLink`
2. Bundles `adb.exe` (platform-tools)
3. Registers a Windows service (**auto start**, restarts on failure)
4. Writes the default config to `%ProgramData%\ScreenLink\screenlink.json`
5. Starts the service

Uninstall:

```powershell
powershell -ExecutionPolicy Bypass -File tools\uninstall-service.ps1          # keep config
powershell -ExecutionPolicy Bypass -File tools\uninstall-service.ps1 -RemoveFiles
```

### 2. Prepare the tablet

1. On the tablet: Settings → About tablet → tap the build number repeatedly to enable
   developer options
2. Enable **USB debugging** in developer options
3. Connect the tablet over USB and tick "Always allow debugging from this computer"
4. Open the tablet app once manually to grant permissions (after that the Windows side
   launches it automatically)

Install the APK (`adb install` is often blocked by MIUI's security centre; `pm install`
works):

```powershell
adb push android\app\build\outputs\apk\debug\app-debug.apk /data/local/tmp/screenlink.apk
adb shell pm install -r -g /data/local/tmp/screenlink.apk
```

### 3. Just use it

Once the service is running everything happens automatically — **no button to press**:

- User logs in → the service launches the agent in the interactive session
- USB plugged in → tunnel established, tablet app launched, handshake done, streaming starts
- USB unplugged → disconnects; plug it back in → recovers automatically

Common commands:

```powershell
Get-Service  ScreenLink            # status
Stop-Service ScreenLink            # stop (also kills the agent)
Start-Service ScreenLink           # start
Get-Content C:\ProgramData\ScreenLink\logs\screenlink-20261201.log -Tail 50   # service log
Get-Content C:\ProgramData\ScreenLink\logs\agent-20261201.log -Tail 50        # agent log
```

### 4. Configuration

Edit `%ProgramData%\ScreenLink\screenlink.json` (restart the service to apply):

```jsonc
{
  "Enabled": true,          // when false the service only writes logs, no streaming
  "Source": "screen",       // screen | window | region | display | session0
  "AgentSession": "console",// console = physical console session (TigerVNC style: mirrors
                            //           the console screen, not the remote desktop)
                            // auto    = the currently active interactive session
                            //           (an RDP session when you are connected remotely)
  "LockSession": true,    // lock: never switch to an RDP remote desktop
                            //   - the tablet's "switch session" request is ignored
                            //   - no automatic fallback to the interactive session when
                            //     the console has no picture
                            //   - the session list sent to the tablet contains only the
                            //     console (the tablet hides the switch entry)
  "CaptureDesktop": "input",// input = input desktop (what is on screen now);
                            // default = the session's default desktop
  "WindowTitle": "",        // case-insensitive substring match; empty = foreground window
  "DisplayName": "",        // Source=display: pick a display by name (device or friendly)
  "DisplayIndex": -1,       // Source=display: pick by index; -1 = automatic
  "Region": { "X": 0, "Y": 0, "Width": 1280, "Height": 720 },
  "Fps": 30,
  "Bitrate": 8000000,
  "MaxWidth": 2048,         // max streamed width (0 = unlimited)
  "MaxHeight": 2048,        // max streamed height (0 = unlimited)
  "TouchReturn": true,      // inject the tablet's touches into Windows
  "AutoLaunchAgent": true,  // let the service launch the agent automatically
  "AgentPath": "",          // empty = ScreenLink.Agent.exe next to the service
  "LogDirectory": "",       // empty = %ProgramData%\ScreenLink\logs
  "AndroidPackage": "com.screenlink.android",
  "AndroidActivity": "com.screenlink.android.MainActivity"
}
```

> **By default the physical console screen is mirrored** (`AgentSession: "console"` +
> `LockSession: true`), the same as TigerVNC / RealVNC service mode: when you connect
> remotely, the tablet shows the monitor at the desk, **not the remote desktop itself**.
>
> `LockSession: true` guarantees it will **never** silently switch to an RDP desktop:
> switch requests from the tablet are ignored, and there is no automatic fallback when
> the console is black (a black screen is better than the wrong picture — you can see a
> black screen at a glance, a wrong picture is invisible).
> If you want "the desktop the user is actually using", set `"AgentSession": "auto"`.

### Virtual display (make Windows believe a monitor exists)

On this machine the USB-C port is DP output; with no monitor attached the resolution is
`0×0` and Windows draws nothing on it. There are three ways to give the session a real
render target:

| Option | How | Cost |
|---|---|---|
| A. Real monitor | plug a DP monitor into the USB-C port → `DISPLAY2` gets a resolution | needs a monitor, zero development |
| B. Virtual display | install an IddCx indirect display driver (Microsoft `IddSampleDriver` / `spacedesk`) | needs WDK build + driver signing |
| C. Reuse the built-in virtual screen | an RDP session already has `Microsoft Remote Display Adapter` | only works inside an RDP session |

```powershell
powershell -File tools\install-virtual-display.ps1          # enumerate / install / verify
powershell -File tools\install-virtual-display.ps1 -Installer D:\dl\spacedeskDRIVER.exe
```

After installing, set `Source` to `"display"` and put that display's name in
`DisplayName` (the agent prints all display devices to the log at startup).

## Interface language

Both the Windows side and the tablet app support **Chinese / English** and follow the
system language by default.

- **Windows**: the language drop-down in the top bar (System default / 中文 / English)
  applies immediately; the choice is stored in `%LOCALAPPDATA%\ScreenLink\ui.json` and
  reused on the next launch.
- **Tablet**: "Interface language" in the settings overlay; the UI is recreated and the
  streaming service keeps running.

## GUI version (optional)

`windows/ScreenLink.Windows/` is a WPF program with a UI, handy for debugging and for
switching the capture source by hand:

```bash
cd windows/ScreenLink.Windows
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o ../publish
```

Output: `windows/publish/ScreenLink.exe` (bundles `tools/platform-tools/adb.exe`).
It starts listening automatically, no button needed; the tablet app must be running
(the Windows side launches it too).

## Tablet app UI

The tablet app is a **display plus lightweight settings**; every picture parameter is
configured on the Windows side.

**First screen (while waiting for a connection)** shows what to do next:

```
┌────────────────────────────────────────────┐
│ ○ Waiting    |  -  |  0 fps  |  latency 0 ms  [⚙] │ ← tap the title bar to collapse
├────────────────────────────────────────────┤
│                                            │
│                  ○                          │
│         Waiting for the Windows side         │
│      Service ready · listening 127.0.0.1:5000│
│         ─────────────────────               │
│    Run ScreenLink on the PC and press "Start"  │
│      1. Enable Developer options → USB debugging │
│      2. Connect the tablet over USB and allow debugging │
│      3. Start ScreenLink on the PC, press "Start streaming" │
│                  [ Settings ]                 │
├────────────────────────────────────────────┤
│ Windows: -   Bitrate: -   GOP: 0s   Source: -  │
│ Device: Pixel Tablet   waiting for Windows       │
└────────────────────────────────────────────┘
```

As soon as the Windows side connects the guide page hides and the picture fills the
screen.

**Tap the top status bar** to collapse/expand the connection details below it.

Tap the **⚙ gear** in the top right (or the "Settings" button on the guide page) to open
the settings overlay:

| Switch | What it does |
|---|---|
| **Touch return** | When off the tablet stops sending taps/swipes. **Synced on both ends** — turning it off on the tablet immediately stops mouse injection on Windows |
| **Keep screen on** | When off the screen is no longer forced on while streaming (saves power) |
| **Show connection info** | Hides the bottom details bar; same as collapsing by tapping the title bar |
| **Native resolution** | 1:1 display without scaling, text stays sharp (black borders). Use it when the source resolution is smaller than the tablet, because "fit to screen" would upscale and blur |

### Choosing the session to mirror

Windows can have several interactive sessions at once (physical console + RDP).
The service (Session 0) is the only process that can enumerate them all; it sends the
list to the tablet with the `SessionList`(0x17) protocol message.

Tap an entry in the tablet's **settings overlay → Mirror session** to switch:

```
Settings overlay
┌────────────────────────────┐
│ Touch return        [ ●──]  │
│ Keep screen on      [ ●──]  │
│ Show connection info[ ●──]  │
│ ──────────────────────────  │
│ Mirror session               │
│ Tap to choose the Windows session to mirror │
│ ● Session 4 · Administrator  │ ← current
│ ○ Session 3 · (console)      │
└────────────────────────────┘
```

Switch flow: the tablet sends `SelectSession`(0x18) → the agent hands the request to the
service and exits → the service launches the agent in the target session → the link is
rebuilt and streaming continues (the UI disconnects for a second or two).

### Adaptive resolution (sharpness)

The tablet reports its **native resolution** in the `Ready` message; older tablet
versions are queried by the Windows side with `adb shell wm size`. Windows then sizes
the video to **1:1 pixels** with the tablet (the tablet scales uniformly, so a size
mismatch would stretch and blur the picture).

Measured (Xiaomi Pad 6S Pro, 2032×3048): video 1968×1088, tablet scale factor 1.03 —
practically no stretching, sharp picture.

## Known limitations

- **Capturing the whole desktop over RDP is slower than capturing a window**:
  reading back the screen DC goes through the RDP display driver, measured 126~254 ms
  per frame (5 fps); on a physical machine this is not an issue (screen DC readback
  takes 1~3 ms and hits 30 fps). When the whole desktop cannot be captured the program
  falls back to "capture the largest visible window".
- The capture resolution is capped at 2048×2048 by default (`MaxWidth` / `MaxHeight`).
  The tablet reports its native resolution and Windows matches the video to **1:1
  pixels** (no stretching, no blur). Encoding 2048×1280 takes only 3 ms, the bottleneck
  is capture, so raising the resolution barely affects the frame rate.
- Encoding uses Microsoft's **software** H.264 encoder, which costs a bit more CPU;
  machines with an Intel iGPU can switch to the hardware encoder (needs a D3D11 texture
  input path, see `docs/MF-ENCODER-NOTES.md`).
- In service mode capture depends on a logged-in interactive session; the picture stops
  when the screen is locked or the user switches, and resumes automatically on logon.
- The tablet app must run **full screen**. If MIUI puts it in a floating window, nobody
  consumes the SurfaceView buffers, decoding stalls and the picture lags by seconds.
  (The manifest forbids floating windows with `resizeableActivity=false`.)
- **Touch return requires the Windows session to be in the "connected" state**:
  as soon as the RDP client disconnects, Windows hands that session's input desktop to
  the secure desktop (Winlogon) and `SendInput` is rejected (ACCESS_DENIED) — this is
  Windows security by design. Check with `query session`; details in
  `docs/SERVICE-ARCHITECTURE.md`.
- **Sharpness depends on the source resolution**: the tablet is 2032×3048 while a Windows
  desktop is often 1920×1080 or smaller, so the picture is upscaled 1.5~2.4× and looks
  soft. For both large and sharp, keep the source resolution as close as possible to the
  tablet's native resolution (enlarge the RDP client window / use the native resolution
  on a physical machine); otherwise use the tablet's "Native resolution" switch for a
  sharp 1:1 picture.

## Self-tests

```bash
cd windows/MfTest
dotnet run --                       # encoder self-test: writes .h264 and validates SPS/PPS/IDR
dotnet run -- sizeprobe1 1280 720   # encode at a given resolution
dotnet run -- e2e 127.0.0.1 5099 60 # end-to-end (start tools/mock-android.js first)
dotnet run -- auto                  # auto connect and disconnect detection
dotnet run -- reconnect             # unplug/replug recovery
dotnet run -- opts                  # SetOptions two-way sync
dotnet run -- adb                   # ADB tunnel test
dotnet run -- capdiag               # capture capability diagnostics
```

Validate the produced stream (needs ffprobe):

```bash
ffprobe -v error -show_entries stream=codec_name,width,height,pix_fmt,profile \
        -of default=noprint_wrappers=1 test-output.h264
```

---

```diff
- If you find this helpful, please star the repo on GitHub ⭐
```
