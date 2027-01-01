# Local AI Speech Enhancement Models (`models/`)

`VoiceClean` runs 100% locally and offline. All 3 ONNX model weights are downloaded into this folder and excluded from git via `.gitignore`.

## Verified Models (v1 — Downloaded & Measured on 2026-12-31)

| Mode | File | Size (Bytes) | Rate / Hop (`FrameShiftInSamples`) | Verified Delay (`speech_with_noise.wav`) | License | SHA-256 | Official Download URL |
| :--- | :--- | :---: | :---: | :---: | :--- | :--- | :--- |
| **Low CPU** | `gtcrn_simple.onnx` | `535,638` | `16 kHz` / `256` (`16.00 ms`) | `0 smp` (`0.00 ms`) *(after 1 withheld initial frame)* | MIT (`Xiaobin-Rong/gtcrn`) | `E77603AC0C23DAC3227DD2D7135B3A585CBEE2679048AECFA886657D3AE1B534` *(matches official `checksum.txt`)* | `https://github.com/k2-fsa/sherpa-onnx/releases/download/speech-enhancement-models/gtcrn_simple.onnx` |
| **Balanced (Default)** | `dpdfnet2_48khz_hr.onnx` | `10,596,848` | `48 kHz` / `480` (`10.00 ms`) | `1920 smp` (`40.00 ms`, `4` frames) | Apache-2.0 (`ceva-ip/DPDFNet`) | `0B399F8A58DC4D70D8CD97541F5C39869406145193B957D00A03B66070944928` | `https://github.com/k2-fsa/sherpa-onnx/releases/download/speech-enhancement-models/dpdfnet2_48khz_hr.onnx` |
| **High (Heavy Noise)** | `dpdfnet8_48khz_hr.onnx` | `14,857,107` | `48 kHz` / `480` (`10.00 ms`) | `1920 smp` (`40.00 ms`, `4` frames) | Apache-2.0 (`ceva-ip/DPDFNet`) | `7B3AFBB260A08FE9AF3D16E3BDA992971BE1E7E951D1DEE7C2D235F5C43F5631` | `https://huggingface.co/Ceva-IP/DPDFNet/resolve/main/onnx/dpdfnet8_48khz_hr.onnx` *(not hosted on `sherpa-onnx` release tag)* |

## Test Audio Fixture
- `speech_with_noise.wav` (`76,770` bytes, `16 kHz`, SHA-256 `9354345A6297F4522E690D337546AA9A686A7E61EEFCD935478A2141B924DB8F`) — official `k2-fsa/sherpa-onnx` sample used for empirical delay validation.

## Note on `High` (`dpdfnet8_48khz_hr.onnx`) on Intel Core `i5-8250U`
- On this PC (15 W TDP, CPU-only), `dpdfnet8_48khz_hr.onnx` exceeds real-time when running 2 concurrent streams (`RTF ≈ 1.15`, `p95 ≈ 1.42`). It remains available for best-effort/single-stream use with the hysteresis overload warning.
- Alternative 16 kHz heavy-noise model hosted on `k2-fsa/sherpa-onnx`: `dpdfnet8.onnx` (`14,623,619` bytes, `PENDING` decision if desired as a faster `High` tier).
