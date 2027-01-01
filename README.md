<div align="center">

<img src="assets/voiceclean-logo.svg" alt="VoiceClean Logo" width="56" height="56" />

<h1>VoiceClean</h1>

<p><strong>Free, 100% local, open-source system-wide AI noise cancellation &amp; voice clarity for Windows (x64).</strong><br />
Works across Discord, Google Meet, Zoom, Microsoft Teams, WhatsApp, Telegram, Messenger, and browser WebRTC calls â€” zero cloud, zero account, zero telemetry.</p>

<br />

<a href="https://github.com/jsphhbna/VoiceClean/releases/latest"><img src="assets/download-voiceclean.svg" alt="Download VoiceClean" width="316" height="72" /></a>

<br /><br />

<p>
  <a href="https://github.com/jsphhbna/VoiceClean/releases"><img src="https://img.shields.io/github/downloads/jsphhbna/VoiceClean/total?style=for-the-badge&label=DOWNLOADS&labelColor=0d0f13&color=14e3c2" alt="Downloads" /></a>&nbsp;<a href="https://github.com/jsphhbna/VoiceClean/releases/tag/v1.0.0"><img src="https://img.shields.io/badge/RELEASE-v1.0.0-14e3c2?style=for-the-badge&labelColor=0d0f13" alt="Release v1.0.0" /></a>&nbsp;<img src="https://img.shields.io/badge/LANGUAGE-C%23%20%7C%20.NET%2010%20%C2%B7%20WPF-0f9d87?style=for-the-badge&labelColor=0d0f13" alt="C# .NET 10 WPF" />&nbsp;<a href="LICENSE"><img src="https://img.shields.io/badge/LICENSE-MIT-1c222d?style=for-the-badge&labelColor=0d0f13" alt="MIT License" /></a>&nbsp;<img src="https://img.shields.io/badge/STATUS-MAINTAINED-2ea043?style=for-the-badge&labelColor=0d0f13" alt="Status: Maintained" />
</p>

</div>

---

## Why VoiceClean?

- **Dual-Side Local AI Cleanup:** Cleans background noise on **both** **Your Microphone** (outbound) and **Speakers & Calls** (inbound) simultaneously on CPU â€” no GPU required.
- **True Stereo `Speaker Boost`:** Turning Speaker Noise Removal off keeps **full independent L/R stereo imaging** (`48 kHz`) for music, videos, and game footsteps while freeing the AI model from RAM. `Call Clean` switches to a single mono AI pass for lower CPU usage during calls.
- **5-Band Stereo Graphic EQ:** Independent L/R biquad bands (`60 Hz`, `230 Hz`, `910 Hz`, `3.6 kHz`, `14 kHz`, `Â±12 dB`) with presets (**Flat** zero-CPU bypass, **Music**, **Gaming / Footsteps**, **Bass Boost**, **Voice / Podcast**, **Movies**, **Custom**), placed safely before the `-1.0 dBFS` look-ahead limiter.
- **Built-In 5s `Test Mic`:** Zero-feedback in-memory Record & Replay tester (`<= 1.92 MB`, no disk writes) with live **Cleaned â†” Raw** comparison and level warnings â€” wakes cleanly from warm Standby and returns without unloading the AI model.
- **`Hold RAW` A/B Bypass:** Hold down on either card to hear unprocessed dry audio with a click-free raised-cosine crossfade (`ModeTransitionFader`).
- **Global Keyboard Hotkeys:** Optional Win32 `RegisterHotKey` shortcuts (all **Unbound** by default â€” zero `WH_KEYBOARD_LL` hooks, zero focus stealing) for Speaker Boost â†” Call Clean, Mic Noise Removal, All Bypass, and Power.
- **Smart Auto-Profile Switching:** Opt-in toggle that switches `Speakers & Calls` to **Call Clean** `1.5 s` after a call app opens `CABLE Output`, returns to **Speaker Boost** `3.0 s` after the call ends, and pauses on mid-call manual overrides.
- **Built for Laptops & Bluetooth:** Warm `Calls Only` Standby (`< 1%` idle CPU, `0 ms` reload wake), non-destructive CPU-overload auto-downgrade (`Ultra 48k â†’ Balanced 48k â†’ Light 16k`), Bluetooth `ContainerId` pairing + `AUDCLNT_E_DEVICE_INVALIDATED` recovery, sleep/resume handling, atomic crash-safe `recovery_state.json` OS-default restore, and zero-allocation real-time WASAPI callbacks.
- **100% Private & Offline:** Zero outbound network calls, zero accounts, zero telemetry.

---

## Requirements & Setup

| Requirement | Notes |
| :--- | :--- |
| **OS** | Windows 10 or Windows 11 (`x64`) |
| **.NET Runtime** | **Already bundled** inside `VoiceClean-Setup-v1.0.0-win-x64.exe` (no separate `.NET` or VC++ Redistributable download required) |
| **VB-CABLE** *(free, separate)* | Required for outbound virtual mic â€” [vb-audio.com/Cable](https://vb-audio.com/Cable/) *(not bundled due to VB-Audio licensing)* |
| **Hi-Fi Cable** *(free, separate)* | Required for inbound virtual speaker â€” [vb-audio.com/Cable](https://vb-audio.com/Cable/) |

### Quick Start
1. Install **VB-CABLE** and **Hi-Fi Cable** as Administrator, then **reboot Windows**.
2. Open Windows Sound Control Panel (`mmsys.cpl`) and lock **both** sides of **Hi-Fi Cable** (`Hi-Fi Cable Input` playback & `Hi-Fi Cable Output` recording) to **`48,000 Hz`** with matching bit depth (e.g., `24-bit, 48000 Hz`).
3. Run **`VoiceClean-Setup-v1.0.0-win-x64.exe`** from [Releases](https://github.com/jsphhbna/VoiceClean/releases/latest) *(unsigned personal build: SmartScreen may ask once â€” click **More info â†’ Run anyway**)*.
4. Open **Settings (âš™)**, select your physical Microphone and Speakers/Headset, and click the **Power** button.

> **Recommended call tweaks:** Leave calling apps on **Default** mic/speaker with their built-in noise suppression turned **OFF** (avoids double-processing), set Windows Sound â†’ Communications to **Do nothing**, and disable `edge://flags/#enable-webrtc-allow-input-volume-adjustment` in Edge/Chrome.

---

## Local AI Models

Models are excluded from git and stored locally in `WpfApp1/models/`. See [WpfApp1/models/README.md](WpfApp1/models/README.md) for checksums and sources.

| Tier | Model | Rate / Hop | Delay | License | Source |
| :--- | :--- | :---: | :---: | :--- | :--- |
| **Light 16k** | `gtcrn_simple.onnx` | `16 kHz` / `256` (`16 ms`) | `0 ms` | MIT | [k2-fsa/sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx/releases/download/speech-enhancement-models/gtcrn_simple.onnx) |
| **Balanced 48k** *(Default)* | `dpdfnet2_48khz_hr.onnx` | `48 kHz` / `480` (`10 ms`) | `40 ms` | Apache-2.0 | [k2-fsa/sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx/releases/download/speech-enhancement-models/dpdfnet2_48khz_hr.onnx) |
| **Ultra 48k** | `dpdfnet8_48khz_hr.onnx` | `48 kHz` / `480` (`10 ms`) | `40 ms` | Apache-2.0 | [Ceva-IP/DPDFNet](https://huggingface.co/Ceva-IP/DPDFNet/resolve/main/onnx/dpdfnet8_48khz_hr.onnx) |

---

## Build from Source

Prerequisites: **.NET 10 SDK** (`win-x64`) and, optionally, **Inno Setup 7** (`winget install --id JRSoftware.InnoSetup.7 -e -s winget -i`) to compile the installer.

```powershell
# 1. Download the 3 ONNX models into WpfApp1\models\ (see WpfApp1\models\README.md)

# 2. Build the solution (Release, 0 warnings / 0 errors)
dotnet build WpfApp1\WpfApp1.slnx -c Release

# 3. Run the automated unit test suite (108 tests)
dotnet test WpfApp1\tests\VoiceClean.Tests\VoiceClean.Tests.csproj -c Release

# 4. Build the self-contained Inno Setup 7 installer (outputs dist\VoiceClean-Setup-v<Version>-win-x64.exe)
powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

Pass `-Version 1.0.1` to `build-installer.ps1` to cut a new versioned setup executable.

---

## Repository Structure

```text
VoiceClean/
â”œâ”€â”€ assets/                   # README visual assets (download-button.svg)
â”œâ”€â”€ installer/
â”‚   â”œâ”€â”€ VoiceClean.iss        # Inno Setup 7 dark-wizard installer script
â”‚   â””â”€â”€ build-installer.ps1   # One-command self-contained build & verification pipeline
â”œâ”€â”€ WpfApp1/
â”‚   â”œâ”€â”€ Directory.Build.props # Deterministic builds, PathMap scrubbing & Release DebugType=none
â”‚   â”œâ”€â”€ WpfApp1.slnx          # .NET 10 solution
â”‚   â”œâ”€â”€ models/README.md      # Official ONNX model sources & SHA-256 checksums
â”‚   â”œâ”€â”€ src/
â”‚   â”‚   â”œâ”€â”€ VoiceClean.Core/  # Pure DSP (EQ, AGC, limiter, resampler, crossfader), routing & state
â”‚   â”‚   â”œâ”€â”€ VoiceClean.Audio/ # WASAPI pipelines, sherpa-onnx engine, BT HFP lifecycle & monitors
â”‚   â”‚   â””â”€â”€ VoiceClean.App/   # Obsidian WPF deck, tray icon, popovers & Win32 global hotkeys
â”‚   â””â”€â”€ tests/                # 108 xUnit tests + audio/routing/BT diagnostic probes
â”œâ”€â”€ diagnostics/              # Technical deep-audit report & diagnostic probes
â”œâ”€â”€ BUILD_PLAN.md             # Architecture & milestone plan
â”œâ”€â”€ PROJECT_STATE.md          # Verification ledger & engineering history
â””â”€â”€ LICENSE                   # MIT License
```

---

## License & Credits

- **VoiceClean** is licensed under the [MIT License](LICENSE).
- Powered by [NAudio](https://github.com/naudio/NAudio), [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx), [GTCRN](https://github.com/Xiaobin-Rong/gtcrn) (MIT), and [DPDFNet](https://github.com/ceva-ip/DPDFNet) (Apache-2.0).
- Virtual audio routing uses free third-party drivers from [VB-Audio](https://vb-audio.com/Cable/) (installed separately by the user, never bundled).
