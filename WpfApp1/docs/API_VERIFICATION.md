# Verified API Reference Sheet (Milestone 0)

Inspected directly from restored NuGet DLLs in `%USERPROFILE%\.nuget\packages` on 2026-12-31.

## 1. `org.k2fsa.sherpa.onnx` `2.0.4` (`lib/net10.0/sherpa-onnx.dll`)

Native runtime pulled automatically via dependency graph:
- `org.k2fsa.sherpa.onnx.runtime.win-x64` `2.0.4` (`runtimes/win-x64/native/onnxruntime.dll`, `sherpa-onnx-c-api.dll`).
- Note: the meta-package also downloads other platform runtimes into the global NuGet cache; `VoiceClean.App` specifies `<RuntimeIdentifier>win-x64</RuntimeIdentifier>` so only `win-x64` ships in build/publish output.

### Exact Speech Denoiser Types (`namespace SherpaOnnx`)
- `OnlineSpeechDenoiser : IDisposable`
  - `ctor(OnlineSpeechDenoiserConfig config)`
  - `int SampleRate { get; }`
  - `int FrameShiftInSamples { get; }`
  - `DenoisedAudio Run(float[] samples, int sampleRate)`
  - `DenoisedAudio Flush()`
  - `void Reset()`
  - `void Dispose()`
- `OnlineSpeechDenoiserConfig` (struct)
  - `OfflineSpeechDenoiserModelConfig Model`
- `OfflineSpeechDenoiserModelConfig` (struct)
  - `OfflineSpeechDenoiserGtcrnModelConfig Gtcrn`
  - `OfflineSpeechDenoiserDpdfNetModelConfig Dpdfnet`
  - `OfflineSpeechDenoiserVoxLockModelConfig Voxlock` *(not used in v1)*
  - `int NumThreads` (set to `1` per pipeline!)
  - `int Debug`
  - `string Provider` (`"cpu"`)
- `OfflineSpeechDenoiserGtcrnModelConfig` (struct)
  - `string Model`
- `OfflineSpeechDenoiserDpdfNetModelConfig` (struct)
  - `string Model`
  - `float AttenuationLimitDb` *(bonus control available for DPDFNet!)*
- `DenoisedAudio` *(does NOT declare `: IDisposable` in 2.0.4, though it exposes `public void Dispose()`!)*
  - `int NumSamples { get; }`
  - `int SampleRate { get; }`
  - `float[] Samples { get; }`
  - `void Dispose()` — **CRITICAL:** wrap every `Run()` / `Flush()` result in `try { ... } finally { result.Dispose(); }` (`using var` fails with `CS1674`) to avoid leaking native memory.

## 2. `NAudio.Wasapi` `3.4.0` (`lib/net9.0/NAudio.Wasapi.dll`)

### Key Modernized APIs (Use These — Do NOT Use Obsolete `WasapiCapture` / `WasapiOut`)
- `NAudio.Wave.WasapiRecorderBuilder`:
  - `WithDevice(MMDevice)` / `WithSharedMode()` / `WithEventSync()` / `WithBufferLength(int ms)` / `WithFormat(WaveFormat)`
  - **`WithMmcssThreadPriority(string taskName)`** (`"Pro Audio"`)
  - `WithCommunicationsMode()` / `WithRawMode()` / `WithLowLatency(bool required)`
  - `Build()` / `BuildAsync()`
- `NAudio.Wave.WasapiRecorder`:
  - `WaveFormat`, `CaptureState`, `LatencyMilliseconds`, `AverageLatency`, `CurrentLatency`
  - `StartRecording()`, `StopRecording()`, `CaptureAsync(CancellationToken)`
  - **`ValueTask DisposeAsync()`** (use for non-blocking BT teardown!)
- `NAudio.Wave.WasapiPlayerBuilder`:
  - `WithDevice(MMDevice)` / `WithSharedMode()` / `WithLatency(int ms)` / `WithEventSync()` / `WithCategory(AudioStreamCategory)`
  - **`WithMmcssThreadPriority(string taskName)`** (`"Pro Audio"`)
  - `WithLowLatency(bool required)` / `WithRawMode()`
  - `Build()` / `BuildAsync()`
- `NAudio.Wave.WasapiPlayer`:
  - `Init(IWaveProvider)`, `Play()`, `Stop()`, `Pause()`, `DeviceMixFormat`, `AverageLatency`, `CurrentLatency`
  - **`ValueTask DisposeAsync()`**
- `NAudio.CoreAudioApi.MMDeviceEnumerator`:
  - `EnumerateAudioEndPoints(DataFlow, DeviceState)`
  - `TryGetDefaultAudioEndpoint(DataFlow, Role, out MMDevice)`
  - **`CreateNotificationClient(bool useSynchronizationContext)`** → `MMDeviceNotificationClient` (pass `false` for background coordinator — no hand-rolled `IMMNotificationClient` needed!)
- `NAudio.CoreAudioApi.AudioSessionManager`:
  - `Sessions` (throws `InvalidOperationException` in 3.x when unavailable — always guard)
  - `AudioSessionControl.GetProcessID` (`uint`), `State` (`AudioSessionState`), `IsSystemSoundsSession`
- `NAudio.CoreAudioApi.PropertyKeys`:
  - Does **NOT** include `PKEY_Device_ContainerId`; defined manually in `VoiceClean.Audio.Com.DevicePropertyKeys` (`{8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c}`, PID `2`).
