---
name: Bug report
about: Report a bug, crash, or streaming issue in PyrolinkVR
title: "[Bug] "
labels: bug
assignees: ""
---

## Summary
A clear, concise description of what went wrong.

## Environment
- **PyrolinkVR version (`VERSION`):** (e.g. `0.93`)
- **Host OS & GPU:** (e.g. Windows 11 / Ubuntu 24.04, discrete or integrated GPU model)
- **Headset & firmware:** (e.g. Play For Dream MR / Meta Quest 3)
- **Network:** (e.g. Wi-Fi 6E 6 GHz / Wi-Fi 7, router model, PC wired Ethernet?)

## Steps to Reproduce
1. ...
2. ...
3. ...

## Expected vs. Actual Behavior
- **Expected:**
- **Actual:**

## Logs & Diagnostics
The streamer writes one **session log bundle** per streaming session, holding the streamer
log, the SteamVR log and the headset's log for that session. See
[docs/troubleshooting.md](../../docs/troubleshooting.md#collecting-a-bug-report) for the
full procedure.

1. Open the **Logs** tab, pick the session from the bundle list, and click **Zip**.
2. Attach the resulting `.zip` to this issue.
3. Click **Copy Summary** and paste the manifest below — it is often enough on its own.

Bundles live in `%LOCALAPPDATA%\PyrolinkVR\logs\sessions\`. If the streamer would not
start at all, attach the probe log (`Downloads > pyrolinkvr-probe.log`) instead.

```text
Paste the bundle manifest here
```
