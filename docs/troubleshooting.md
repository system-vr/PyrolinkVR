# Troubleshooting PyrolinkVR

A progressive-isolation debugging flow: test one layer at a time, PC first, then the
Wi-Fi link, then the headset, then real VR. A failure is much easier to place when you
know which step it stopped working at.

## Requirements

- Windows 10/11 x64 or Linux on the PC, with the .NET 10 desktop runtime if you did not
  use a self-contained build. If launch fails with a runtime error, install it from
  <https://dotnet.microsoft.com/download/dotnet/10.0>.
- A Wi-Fi network both the PC and the headset can reach. **5 GHz or 6 GHz strongly
  preferred; 2.4 GHz will not carry 40 Mbps reliably.** The VR default bitrate is
  1500 Mbps, which realistically needs Wi-Fi 6e/7 at 160 MHz; the desktop-mirror
  default is much lower and tolerates more.

## Step 1 — smoke test the streamer on the PC alone

```powershell
cd streamer\PyrolinkVR.Streamer
dotnet run
```

Runs the loopback self-test (capture → encode → decode, all in one process). Expect
`frames 100/100` or similar and exit code 0. If this fails, fix the PC before involving
the headset.

Desktop capture uses DXGI Desktop Duplication (the `capture` log line shows a tiny
blit/acquire cost). If DXGI is unavailable it falls back to GDI automatically; run
`pyrolinkvr-stream --list` to see which backend is active.

## Step 2 — PC to PC sanity check (optional but recommended)

```powershell
cd streamer\PyrolinkVR.Streamer ; dotnet run -- --host    # first PC
cd streamer\PyrolinkVR.Viewer  ; dotnet run -- <PC-IP>    # second PC
```

Expect: a window on the second PC showing the first PC's screen, with live decode/fps
stats in the title bar.

## Step 3 — the headset probe

The probe (`codec/android-probe`, built by `scripts/build-client.sh`) is an on-device
decode benchmark and Wi-Fi receiver with no OpenXR dependency. Build and install it, then
launch **PyrolinkVR probe**.

The first screen shows device info immediately: GPU name, Vulkan API version, and
whether the codec device created at all. If that line says `FAILED`, the headset is the
problem — the rest of the pipeline will not work either.

If the app closes on startup: reopen it and tap **Export log**. That saves
`pyrolinkvr-probe.log` to Downloads (and copies it to the clipboard). The log also lives
at `Android/data/com.pyrolinkvr.probe/files/probe.log` on headset storage.

## Step 4 — decode benchmark on the headset

Tap **Decode full panel eye** (2064×2208, 200 frames, 40 Mbps). Expect a few seconds of
encode warmup, then percentiles and a verdict:

| Verdict | Meaning |
|---|---|
| `comfortable` | full panel decode is viable |
| `workable` | decode fits but the frame budget is tight |
| `over budget` | canvas must shrink or foveation harden |

Tap **Decode Quest 3 eye** for the 1680×1760 canvas as a cross-check.

## Step 5 — Wi-Fi measurement

First confirm the PC and headset are on the same network:

```powershell
pyrolinkvr-netprobe.exe --interfaces
```

That lists the PC's IPv4 addresses. The headset IP (from its Wi-Fi settings) should be
in the same subnet as one of them. The sender also prints which local address it sends
from, so a wrong network is obvious.

On the headset tap **Measure Wi-Fi** first (it listens for 15 s), then on the PC:

```powershell
cd streamer\PyrolinkVR.NetProbe
dotnet run -- --send <headset-IP>
```

Defaults: 40 Mbps for 15 s to UDP 40400. The headset screen reports throughput, loss,
reordering and inter-arrival gaps. If nothing arrives: Windows Firewall on the PC
(allowing UDP outbound is normally fine — the usual block is the network profile being
**Public**), or AP/client isolation on the router.

The headset logs its Wi-Fi link (link speed, band, Wi-Fi standard, RSSI, and channel
width when available) above the result, and the sender stamps the offered rate into the
packets, so the log shows `offered 500.0 Mbps` next to the achieved throughput. Read
achieved against the link speed: ~225 Mbps on an 80 MHz link is expected; the same
number on 160 MHz would be low.

## Step 6 — Wi-Fi headroom (automatic ceiling search)

40 Mbps only confirms the link works; the design target is 500 Mbps on the wire. The
probe finds the ceiling itself — no manual rate stepping:

1. On the headset tap **Auto Wi-Fi ladder**. It waits for traffic, then measures 3 s
   windows and walks the load to the link's clean capacity.
2. On the PC, start the sustained flood (the cap just needs to be above the ceiling;
   1000 Mbps is the default):

   ```powershell
   cd streamer\PyrolinkVR.NetProbe
   dotnet run -- --ladder --send <headset-IP>
   ```

3. Wait ~30 s. The headset logs a table (achieved / loss / worst-gap / decision per
   window) and a final `CEILING: N Mbps clean` line.

The search uses the same control law as the live adaptive-bitrate loop: cut the rate
multiplicatively when a window shows congestion (loss > 1% or a queueing gap over
20 ms), climb additively when windows are clean. So the ceiling it reports is the
starting target the ABR loop will then track per frame.

Read the ceiling against the Wi-Fi link line: ~225 Mbps on an 80 MHz link is the link
used to capacity; the same ceiling on 160 MHz points to interference, or the headset
negotiating a narrower channel than the router offers.

A manual single-rate test still works for a one-off check at a fixed rate:
`dotnet run -- --send <ip> --mbps N`.

## Step 7 — the VR client (first bring-up)

This is the proof that the whole path works in the headset: capture on the PC, encode,
send over Wi-Fi, decode on the headset, present to both eyes via OpenXR.

1. On the PC, start the streamer in host mode (`pyrolinkvr-stream --host`, or
   `dotnet run -- --host` from `streamer/PyrolinkVR.Streamer`). It prints the canvas
   size and waits for a client. Note the PC's IP (the same one
   `pyrolinkvr-netprobe --interfaces` shows).
2. Install `pyrolinkvr-<version>-android.apk` and launch **PyrolinkVR**. It opens a 2D
   control screen: enter the PC's IP (or pick it from discovery in the lobby) and tap
   **Connect**.
3. Put the headset on. The streamed desktop should appear in both eyes. The control
   screen shows live stats (fps, frames decoded/presented, datagrams, rejected,
   decode ms).

### Desktop mirror vs real VR

There are two ways to run the streamer, and they are different products:

- `pyrolinkvr-stream --host` mirrors this PC's desktop into the headset. Same image to
  both eyes: no stereo, no head tracking. Fine for reading a screen; not VR.
- `pyrolinkvr-stream --host --vr` is real VR. It takes stereo frames from the SteamVR
  driver, so games render properly and the headset's head tracking drives them. Needs
  SteamVR running and the driver installed (Step 8).

Both need the client to connect the same way. The client adapts: it logs
`layout side-by-side stereo` for `--vr` and `layout mono` for a desktop mirror.

### Video Codec Modes

You can switch codecs live in the Streamer UI (**Advanced → Video Codec**: `Hybrid (Default)`
or `PyroWave`) or via CLI (`--codec <hybrid|pyrowave|h264|hevc|av1>`):

- **Hybrid (`--codec hybrid`, default on Android & Steam Frame headsets):** Encodes the
  full-FOV periphery as one packed stereo 10-bit HEVC stream (View 0, dynamically scaled
  `12–90 Mbps` by pixel rate and headset tier) and the eye-tracked focus tiles as
  intra-frame PyroWave (Views 2 & 3) in parallel on separate silicon (MediaCodec on
  Android; V4L2 M2M `iris_driver` + DMA-BUF on Steam Frame). Best balance of Wi-Fi
  efficiency, crisp focus, and low decode latency; automatically falls back to pure
  PyroWave if the PC or headset lacks hardware HEVC.
- **PyroWave (`--codec pyrowave`):** Pure intra-frame GPU wavelet across all 4 views
  (zero inter-frame IDR stalls, lowest encode latency on high-bandwidth Wi-Fi 6E/7 or
  wired USB 3 / Ethernet).
- **CLI-only single-stream codecs (`--codec h264|hevc|av1`):** Single-stream
  foveation-warped hardware encoding (NVIDIA NVENC, AMD AMF, or Intel HW MFT) retained
  for CLI testing on constrained links.

Expect the desktop mirror to be smooth: on a Quest 3 reference setup, 87 fps into a
90 Hz display with ~3% reprojection and 0 dropped frames is the known-good shape.

## Step 8 — real VR through SteamVR

Do this after Step 7 works. It needs SteamVR on the PC and the driver registered.

1. **Close SteamVR first.** A running `vrserver` keeps its own copy of the driver list,
   so registering while it runs appears to succeed and then does nothing.
2. Install the driver: `vrdriver\install-driver.ps1` (Windows) or
   `~/.local/share/pyrolinkvr/opt/install-driver.sh` (Linux). Verify with
   `pyrolinkvr-stream --list`.
3. Start SteamVR. The headset should appear as **PyrolinkVR HMD** in the SteamVR
   window. If it does not, the driver did not load — check `Steam\logs\vrserver.txt`
   for a line mentioning `pyrolinkvr`.
4. Start the streamer in VR mode: `pyrolinkvr-stream --host --vr`. It announces the
   canvas it got from the driver — expect something like
   `3136x1348 side-by-side, 1568x1348 each (stereo)` — and a VR default bitrate of
   1500 Mbps. Override with `--mbps` if the link cannot carry it.
5. Connect from the headset as in Step 7.

## What a working session looks like

Reference log lines, measured end to end on the known-good path:

```text
streamer   pose 91139 (0.27, 0.93, -0.25)          — headset pose, advancing
client     layout side-by-side stereo
           stream 78-82 fps, present 90.0 fps, reproj 13%, dropped 0
driver     vrserver.txt: pose NNNNN height 0.929771 m (as reported by the headset)
```

The height in the last line is the headset's real height. If it stays fixed while you
move, the tracking uplink is broken and the world will not move with you.

### Client stats line, line by line

```text
present 180: decode 0.7 ms cost 11.5 ms | stream 2.0 fps, present 89.4 fps |
repeated 176 | wait 11.1 ms shouldRender=1 views=0xf
```

| Field | Meaning |
|---|---|
| `decode` / `cost` | cost of one frame. Small numbers mean the headset is not the limit. |
| `stream N fps` | NEW frames arriving from the PC. Low is **normal** on a static desktop. |
| `present N fps` | the display-rate loop. This should stay near the headset refresh rate even when stream fps is low. |
| `repeated N` | presents that reused the previous frame because nothing new arrived. |
| `wait` | how long `xrWaitFrame` blocked. ~11 ms at 90 Hz means the runtime is scheduling us; hundreds of ms means it is not. |
| `shouldRender` | the runtime's own "please draw this frame" flag. |
| `views` | `XrViewStateFlags`. `0xf` means position and orientation are both valid. |

Both rates use a rolling ~2 s window, so an idle period does not drag the number down
after the desktop starts moving again.

### Other log lines

| Line | Meaning |
|---|---|
| `probe frame N: centre pixel R=.. G=.. B=..` | what was actually rendered (probe) |
| `presenting layer: ...` | `xrEndFrame` accepted the layer |
| `permission org.khronos.openxr...: GRANTED\|DENIED` | OpenXR loader permission state |
| `suggested bindings <profile>: XR_SUCCESS` | which controller profile bound |
| `input action set created and attached` | input stack initialised |
| `path GPU` / `path CPU fallback` | which encode path the streamer is using |

If the screen is still black, the runtime side of the story comes from adb:

```bash
adb logcat -c
# tap Connect, wait ~15 s
adb logcat -d > logcat.txt
adb shell dumpsys activity activities | findstr /i "pyrolinkvr topResumed"
adb shell dumpsys window | findstr /i "pyrolinkvr mCurrentFocus mFocusedApp"
adb shell dumpsys SurfaceFlinger --list | findstr /i "pyrolinkvr"
```

## Things that look like bugs and are not

- `vrserver.txt` says `SubmitLayer: matched pose 0, latest pose 0, history 0`. That line
  is logged **once**, on the very first frame, which happens before any pose can
  possibly have arrived. It reads zero in a healthy session. Judge tracking by whether
  client frame numbers advance alongside driver pose ids.
- The first couple of seconds show `reproj 99%` and a low stream rate. That is startup:
  the client is presenting before the first real frame has decoded. It settles within
  about two seconds.
- On a static desktop, `stream` fps drops toward zero while `present` fps stays at the
  refresh rate. That is the newest-frame present path working correctly — new frames
  only exist when the desktop changes.

## Collecting a bug report

The streamer writes one **session log bundle** per streaming session: a folder holding
everything needed to diagnose that session, so a bug report is one attachment instead of a
scavenger hunt across three machines.

### Where bundles live

```
%LOCALAPPDATA%\PyrolinkVR\logs\sessions\
  20261203-214004\                  <- one folder per session
    pyrolinkvr-client.log.txt       <- the headset's log, pulled over the wire
    streamer.log                    <- this session's slice of the streamer log
    vrserver.txt                    <- this session's slice of the SteamVR log
    vrserver.previous.txt           <- the prior SteamVR run's tail, when SteamVR kept one
    session.json                    <- machine-readable summary
    manifest.txt                    <- human-readable summary, paste this into an issue
  20261203-214004-snap-214530\      <- a mid-session snapshot, same layout
```

A bundle is written automatically when a session ends. **Capture Now** on the Logs tab (or
**Collect logs...** in the tray menu) writes a snapshot without stopping the stream, which
is what you want when something is going wrong *right now*.

### Getting a bundle to attach (1-click)

Session bundles are saved automatically when a stream ends and redacted by default (no
usernames, IPs, MAC addresses, or Steam IDs).

1. Open the **Logs** tab (or click **Report Issue** inside the **Health** drawer).
2. Click **Report Issue** to zip and highlight the latest redacted `.zip` in your file
   manager, copy a diagnostic summary to your clipboard, and open a pre-filled GitHub
   issue form — then drag and drop the highlighted `.zip` onto the form.
3. For Discord or Reddit, click **Share / Copy** to copy the compact Markdown summary and
   highlight the `.zip` without opening GitHub.
4. You can also click **Zip** (creates and highlights the `.zip`) or **Manifest** (copies
   the raw `manifest.txt`) for any older session in the list.

Bundles are pruned to the newest 20 folders or 200 MB, whichever comes first, so old
sessions do not accumulate. Snapshots and final bundles share that budget.

### What is in a bundle

- `streamer.log` is sliced by a session marker, not by byte offset, so it survives the
  10 MB rollover.
- `vrserver.txt` is sliced by the session's timestamp range, because SteamVR's log is
  shared with every other VR app and is unbounded.
- `vrserver.previous.txt` is the *prior* SteamVR run, so it is never inside the session
  window. The tail is kept instead, and the manifest says so. It is the file to read when
  the current run looks healthy but the problem started earlier.
- `pyrolinkvr-client.log.txt` is the tail of the headset's log, capped at 512 KB by
  default. The headset's log is never truncated on device, so a long-lived install can
  hold megabytes; the tail is what explains a failure.
- Redaction is **on** by default: user names, Steam IDs, MAC addresses and IP addresses
  are replaced before anything is written. Turn it off on the Audio & System tab only if
  you need the raw values, and read the bundle before you attach it.

### Steam Frame (SteamOS ARM64)

- **Always launch via `pyrolinkvr-frame.sh`:** When adding PyrolinkVR as a non-Steam app
  on Steam Frame, point Steam at `pyrolinkvr-frame.sh` at the root of the extracted zip —
  not `bin/pyrolinkvr-frame`. The wrapper strips Steam's `LD_LIBRARY_PATH` and `MESA_*`
  overrides (which break native ARM64 Mesa/Turnip), restores executable bits if a GUI
  archiver stripped them, and captures stdout/stderr (Vulkan loader, Granite, and SteamVR
  client output) to `~/.local/share/pyrolinkvr/console.log`.
- **Crash and disconnect logs survive relaunch:** Every startup rotates `client.log` to
  `client.previous.log` and `console.log` to `console.previous.log` under
  `~/.local/share/pyrolinkvr/`.
- **Exporting logs from the VR lobby:** Selecting **Export Logs** copies all four files
  (`pyrolinkvr-client.log`, `pyrolinkvr-client.previous.log`, `pyrolinkvr-console.log`,
  and `pyrolinkvr-console.previous.log`) into `~/Downloads/` and uploads a combined tail
  bundle directly to the PC streamer (`%LOCALAPPDATA%\PyrolinkVR\logs\client-upload-*.log`).

### Also include

1. The device info line from probe launch (or its failure text).
2. The exported probe log (`Downloads > pyrolinkvr-probe.log`) if startup failed.
3. A screenshot of the full-panel decode results.
4. The exported log after **Auto Wi-Fi ladder**.
5. For the VR client: whether the desktop appeared, and the stats line.