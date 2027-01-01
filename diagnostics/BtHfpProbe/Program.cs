using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceClean.Audio.Denoising;
using VoiceClean.Audio.Engine;
using VoiceClean.Core.Buffers;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;
using VoiceClean.Core.State;

namespace BtHfpProbe;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var durationSec = 10;
        var mode = "auto"; // auto | bt | realtek | usb | id:<substr>
        var tierArg = "balanced"; // balanced | lowcpu
        var saveWavs = true;

        foreach (var a in args)
        {
            if (a.StartsWith("--seconds=", StringComparison.OrdinalIgnoreCase) && int.TryParse(a[10..], out var s))
                durationSec = Math.Clamp(s, 3, 30);
            else if (a.StartsWith("--device=", StringComparison.OrdinalIgnoreCase))
                mode = a[9..];
            else if (a.StartsWith("--tier=", StringComparison.OrdinalIgnoreCase))
                tierArg = a[7..].ToLowerInvariant();
            else if (a.Equals("--no-wav", StringComparison.OrdinalIgnoreCase))
                saveWavs = false;
        }

        Console.WriteLine("=== VoiceClean Phase 3 Read-Only Diagnostic Probe ===");
        Console.WriteLine($"Time: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");

        using var enumerator = new MMDeviceEnumerator();
        PrintDefaults(enumerator);

        var activeCaptures = new List<(string Id, string Name, int Rate, int Ch, int Bits, string Enc, bool IsHfp)>();
        using (var col = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            Console.WriteLine("\n--- Active Capture Endpoints ---");
            foreach (var d in col)
            {
                using (d)
                {
                    using var ac = d.CreateAudioClient();
                    var mf = ac.MixFormat;
                    var isHfp = DeviceClassification.IsBluetoothHandsFree(d.FriendlyName);
                    Console.WriteLine($"  {(isHfp ? "[BT-HFP]" : "        ")} {d.FriendlyName} | {mf.SampleRate} Hz, {mf.Channels}ch, {mf.BitsPerSample}-bit {mf.Encoding} | {d.ID}");
                    activeCaptures.Add((d.ID, d.FriendlyName, mf.SampleRate, mf.Channels, mf.BitsPerSample, mf.Encoding.ToString(), isHfp));
                }
            }
        }

        if (mode.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var selected = mode.ToLowerInvariant() switch
        {
            "bt" => activeCaptures.FirstOrDefault(c => c.IsHfp),
            "realtek" => activeCaptures.FirstOrDefault(c => c.Name.Contains("Realtek", StringComparison.OrdinalIgnoreCase)),
            "usb" => activeCaptures.FirstOrDefault(c => !c.IsHfp && !DeviceClassification.IsVirtualCable(c.Name) && !c.Name.Contains("Realtek", StringComparison.OrdinalIgnoreCase)),
            _ when mode.StartsWith("id:", StringComparison.OrdinalIgnoreCase) =>
                activeCaptures.FirstOrDefault(c => c.Name.Contains(mode[3..], StringComparison.OrdinalIgnoreCase) || c.Id.Contains(mode[3..], StringComparison.OrdinalIgnoreCase)),
            _ => activeCaptures.FirstOrDefault(c => c.IsHfp)
                 is { Id: not null } hfp ? hfp
                 : activeCaptures.FirstOrDefault(c => c.Name.Contains("Realtek", StringComparison.OrdinalIgnoreCase)),
        };

        if (string.IsNullOrEmpty(selected.Id))
        {
            Console.WriteLine($"\nNo matching active capture endpoint for --device={mode}.");
            if (mode.Equals("bt", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Connect a Bluetooth headset in HFP/Hands-Free mode and re-run.");
            }

            return 2;
        }

        Console.WriteLine($"\nSelected Capture: {selected.Name} ({selected.Rate} Hz, {selected.Ch}ch, {selected.Bits}-bit {selected.Enc})");
        Console.WriteLine($"Capturing {durationSec} s of RAW WASAPI audio (speak normally with short pauses)...\n");

        using var dev = enumerator.GetDevice(selected.Id);
        using var recorder = await new WasapiRecorderBuilder()
            .WithDevice(dev)
            .WithSharedMode()
            .WithEventSync()
            .WithBufferLength(10)
            .WithMmcssThreadPriority("Pro Audio")
            .BuildAsync();

        var mix = recorder.WaveFormat;
        var kind = WaveFormatHelper.GetSampleFormatKind(mix);
        var channels = mix.Channels;
        var rate = mix.SampleRate;
        var monoScratch = new float[Math.Max(4096, rate)];

        var rawSamples = new List<float>(rate * (durationSec + 2));
        var packetBytes = new List<int>(durationSec * 120);
        var packetIntervalsMs = new List<double>(durationSec * 120);
        var emptyPackets = 0;
        var silentFlagPackets = 0;
        var glitchFlagPackets = 0;
        var sw = new Stopwatch();
        double lastMs = -1;
        object gate = new();

        recorder.DataAvailable += (buf, flags, _, _) =>
        {
            var nowMs = sw.Elapsed.TotalMilliseconds;
            lock (gate)
            {
                if (buf.Length == 0)
                {
                    emptyPackets++;
                    return;
                }

                if (lastMs >= 0) packetIntervalsMs.Add(nowMs - lastMs);
                lastMs = nowMs;
                packetBytes.Add(buf.Length);
                if (flags.HasFlag(AudioClientBufferFlags.Silent)) silentFlagPackets++;
                if (flags.HasFlag(AudioClientBufferFlags.DataDiscontinuity)) glitchFlagPackets++;

                var frames = ChannelTools.NormalizeAndDownmixToMono(
                    buf, kind, channels, flags.HasFlag(AudioClientBufferFlags.Silent), monoScratch, out _);
                for (var i = 0; i < frames; i++) rawSamples.Add(monoScratch[i]);
            }
        };

        sw.Start();
        recorder.StartRecording();
        await Task.Delay(durationSec * 1000);
        recorder.StopRecording();
        await recorder.DisposeAsync();
        sw.Stop();

        var raw = rawSamples.ToArray();
        Console.WriteLine($"=== RAW WASAPI CAPTURE TELEMETRY ({raw.Length} samples, {(double)raw.Length / rate:F2} s) ===");
        Console.WriteLine($"WaveFormat: {mix.SampleRate} Hz, {mix.Channels}ch, {mix.BitsPerSample}-bit, Encoding={mix.Encoding}, Kind={kind}");
        Console.WriteLine($"DataPackets: {packetBytes.Count} | EmptyPackets(0B)={emptyPackets} | SilentFlag={silentFlagPackets} | DataDiscontinuity={glitchFlagPackets}");
        if (packetBytes.Count > 0)
        {
            var sb = packetBytes.OrderBy(x => x).ToArray();
            Console.WriteLine($"Packet bytes: min={sb[0]}, median={Pct(sb, 50)}, max={sb[^1]}");
        }
        if (packetIntervalsMs.Count > 0)
        {
            var si = packetIntervalsMs.OrderBy(x => x).ToArray();
            Console.WriteLine($"Inter-arrival ms: min={si[0]:F2}, median={Pct(si, 50):F2}, p95={Pct(si, 95):F2}, p99={Pct(si, 99):F2}, max={si[^1]:F2}");
            Console.WriteLine($"Gaps > 20 ms: {si.Count(x => x > 20.0)} | Gaps > 30 ms: {si.Count(x => x > 30.0)} | Gaps > 50 ms: {si.Count(x => x > 50.0)}");
        }

        AnalyzeSignal("1. RAW Capture", raw, rate);

        // Stage-by-stage offline replay matching AudioPipeline.cs exactly
        var tier = tierArg == "lowcpu" ? PerformanceTier.LowCpu : PerformanceTier.Balanced;
        var modelsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "WpfApp1", "src", "VoiceClean.App", "bin", "Release", "net10.0-windows", "win-x64", "models"));
        if (!Directory.Exists(modelsDir))
            modelsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "WpfApp1", "models"));

        var manager = new ModelManager(modelsDir);
        using var denoiser = manager.CreateDenoiser(tier, numThreads: 1);
        var modelRate = denoiser.SampleRate;
        var frameSize = denoiser.FrameShiftInSamples;

        Console.WriteLine($"\n=== STAGE-BY-STAGE REPLAY (Tier={tier}, Model={denoiser.ModelName}, ModelRate={modelRate} Hz, Frame={frameSize} smp) ===");

        // 2. Post-resampler (chunked like ~10 ms WASAPI callbacks)
        var inResampler = new StreamingResampler();
        var postResamp = new List<float>(raw.Length * 3);
        var stepChunk = Math.Max(1, rate / 100);
        var resampScratch = new float[stepChunk * 8];
        for (var off = 0; off < raw.Length; off += stepChunk)
        {
            var len = Math.Min(stepChunk, raw.Length - off);
            var n = inResampler.Process(raw.AsSpan(off, len), resampScratch, rate, modelRate, 0.0, out _);
            for (var i = 0; i < n; i++) postResamp.Add(resampScratch[i]);
        }
        var resampledArr = postResamp.ToArray();
        AnalyzeSignal($"2. Post-Resampler ({rate}->{modelRate} Hz)", resampledArr, modelRate);

        // 3. Post-denoiser (exact FIFO framing + real RTF measurement)
        var fifo = new FifoFrameAccumulator(16_384, frameSize);
        var frameBuf = new float[frameSize];
        var wetBuf = new float[frameSize * 4];
        var postDen = new List<float>(resampledArr.Length);
        var hopProcSw = new Stopwatch();
        var hopTimesMs = new List<double>();
        for (var off = 0; off < resampledArr.Length; off += stepChunk)
        {
            var len = Math.Min(stepChunk, resampledArr.Length - off);
            fifo.Push(resampledArr.AsSpan(off, len));
            while (fifo.TryPopFrame(frameBuf))
            {
                hopProcSw.Restart();
                var wc = denoiser.Process(frameBuf, wetBuf);
                hopProcSw.Stop();
                hopTimesMs.Add(hopProcSw.Elapsed.TotalMilliseconds);
                for (var i = 0; i < wc; i++) postDen.Add(wetBuf[i]);
            }
        }
        var denArr = postDen.ToArray();
        var hopDurMs = 1000.0 * frameSize / modelRate;
        if (hopTimesMs.Count > 0)
        {
            var sh = hopTimesMs.OrderBy(x => x).ToArray();
            Console.WriteLine($"Denoiser RTF: mean={sh.Average() / hopDurMs:F3}, p95={Pct(sh, 95) / hopDurMs:F3}, max={sh[^1] / hopDurMs:F3} (hop={hopDurMs:F1} ms)");
        }
        AnalyzeSignal("3. Post-Denoiser (100% wet)", denArr, modelRate);

        // 4. Post DC + 78 Hz HPF + AGC
        var dc = new DcBlocker(); dc.Configure(modelRate, 15.0);
        var hpf = new BiquadFilter(); hpf.ConfigureHighPass(modelRate, VoiceClarityChain.DefaultHpfCutoffHz);
        var agc = new AdaptiveGainCompressor(); agc.Configure(modelRate);
        var postAgc = denArr.ToArray();
        dc.ProcessInPlace(postAgc);
        hpf.ProcessInPlace(postAgc);
        agc.ProcessInPlace(postAgc, boostAmount: 1.0f);
        AnalyzeSignal("4. Post-DC/HPF/AGC (100% boost)", postAgc, modelRate);

        // 5. Full VoiceClarityChain (EQ + 4 ms look-ahead limiter @ 100% boost)
        var chain = new VoiceClarityChain(); chain.Configure(modelRate, boostAmount: 1.0f, includeInternalHpf: false);
        var postChain = denArr.ToArray();
        dc.Reset(); hpf.Reset();
        dc.ProcessInPlace(postChain);
        hpf.ProcessInPlace(postChain);
        chain.ProcessInPlace(postChain, boostAmount: 1.0f);
        AnalyzeSignal("5. Post-EQ+Limiter (100% boost)", postChain, modelRate);

        // 6. Simulated 12 ms target renderRing underrun count driven by actual captured packet arrival times
        var outResampler = new StreamingResampler();
        var out48k = new List<float>(postChain.Length * 3);
        for (var off = 0; off < postChain.Length; off += frameSize)
        {
            var len = Math.Min(frameSize, postChain.Length - off);
            var n = outResampler.Process(postChain.AsSpan(off, len), resampScratch, modelRate, 48_000, 0.0, out _);
            for (var i = 0; i < n; i++) out48k.Add(resampScratch[i]);
        }
        AnalyzeSignal("6. Post-Output-Resampler (->48 kHz)", out48k.ToArray(), 48_000);

        // Estimate UnderrunFader triggers from actual packet inter-arrival intervals
        if (packetIntervalsMs.Count > 0)
        {
            var capMs = 42.67;
            var fillMs = 12.0; // AudioPipeline RenderTargetPrefillMs default
            var underruns = 0;
            var minFill = fillMs;
            var maxFill = fillMs;
            foreach (var dt in packetIntervalsMs)
            {
                fillMs -= dt;
                if (fillMs < 0)
                {
                    underruns++;
                    fillMs = 0;
                }
                minFill = Math.Min(minFill, fillMs);
                fillMs = Math.Min(capMs, fillMs + Math.Min(dt, 20.0)); // approx packet refill
                maxFill = Math.Max(maxFill, fillMs);
            }
            Console.WriteLine($"\nSimulated 12 ms RenderRing (from raw arrival gaps): est_underruns={underruns}, minFill={minFill:F1} ms, maxFill={maxFill:F1} ms");
        }

        if (saveWavs)
        {
            var outDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "captures");
            Directory.CreateDirectory(outDir);
            var tag = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            WriteWav(Path.Combine(outDir, $"{tag}_1_raw_{rate}.wav"), raw, rate);
            WriteWav(Path.Combine(outDir, $"{tag}_2_post_resamp_{modelRate}.wav"), resampledArr, modelRate);
            WriteWav(Path.Combine(outDir, $"{tag}_3_post_denoise_{modelRate}.wav"), denArr, modelRate);
            WriteWav(Path.Combine(outDir, $"{tag}_5_post_chain_{modelRate}.wav"), postChain, modelRate);
            WriteWav(Path.Combine(outDir, $"{tag}_6_out_48k.wav"), out48k.ToArray(), 48_000);
            Console.WriteLine($"\nSaved WAV snapshots to: {Path.GetFullPath(outDir)}");
        }

        return 0;
    }

    private static void PrintDefaults(MMDeviceEnumerator e)
    {
        Console.WriteLine("\n--- Current OS Default Endpoints ---");
        foreach (var flow in new[] { DataFlow.Capture, DataFlow.Render })
        {
            foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
            {
                try
                {
                    using var d = e.GetDefaultAudioEndpoint(flow, role);
                    Console.WriteLine($"  {flow,-7} {role,-14}: {d.FriendlyName}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  {flow,-7} {role,-14}: <none> ({ex.Message})");
                }
            }
        }
    }

    private static void AnalyzeSignal(string label, float[] s, int rate)
    {
        if (s.Length == 0)
        {
            Console.WriteLine($"[{label}] EMPTY");
            return;
        }

        double sum = 0, sumSq = 0;
        float peak = 0;
        var clipped = 0;
        var zeroRuns = 0;
        var curZero = 0;
        var maxZeroRun = 0;
        var nonFinite = 0;
        var thresholdZero = 1e-6f;
        var minZeroRunSamples = Math.Max(8, rate / 1000); // >= 1 ms exact zero

        foreach (var x in s)
        {
            if (!float.IsFinite(x)) { nonFinite++; continue; }
            sum += x;
            sumSq += x * x;
            var a = MathF.Abs(x);
            if (a > peak) peak = a;
            if (a >= 0.999f) clipped++;
            if (a <= thresholdZero) curZero++;
            else
            {
                if (curZero >= minZeroRunSamples) zeroRuns++;
                if (curZero > maxZeroRun) maxZeroRun = curZero;
                curZero = 0;
            }
        }
        if (curZero >= minZeroRunSamples) zeroRuns++;
        if (curZero > maxZeroRun) maxZeroRun = curZero;

        var mean = sum / s.Length;
        var rms = Math.Sqrt(sumSq / s.Length);
        var rmsDb = rms <= 1e-9 ? -120 : 20 * Math.Log10(rms);
        var peakDb = peak <= 1e-9 ? -120 : 20 * Math.Log10(peak);
        var crestDb = peakDb - rmsDb;

        // Rough band energy ratios via Goertzel/DFT over representative sub-frames
        var lowDb = BandEnergyDb(s, rate, 60, 300);
        var midDb = BandEnergyDb(s, rate, 300, 4000);
        var hiDb = BandEnergyDb(s, rate, 4000, Math.Min(8000, rate / 2 - 50));
        var ultraDb = rate > 16_000 ? BandEnergyDb(s, rate, 8000, Math.Min(16000, rate / 2 - 50)) : -120.0;

        Console.WriteLine($"[{label}] RMS={rmsDb:F1} dBFS | Peak={peakDb:F1} dBFS | Crest={crestDb:F1} dB | DC={mean:+0.0000;-0.0000} | Clipped={clipped} | NaN/Inf={nonFinite} | ZeroRuns>=1ms={zeroRuns} (max {1000.0 * maxZeroRun / rate:F1} ms)");
        Console.WriteLine($"   Bands (dBFS avg): Low(60-300)={lowDb:F1} | Speech(300-4k)={midDb:F1} | Sizzle(4k-8k)={hiDb:F1}" + (rate > 16_000 ? $" | Ultra(8k-16k)={ultraDb:F1}" : ""));
    }

    private static double BandEnergyDb(float[] s, int rate, double fLo, double fHi)
    {
        if (fHi <= fLo || s.Length < 512) return -120.0;
        const int nfft = 512;
        var bins = 0;
        double total = 0;
        var frames = Math.Min(40, s.Length / nfft);
        if (frames <= 0) return -120.0;

        var stride = Math.Max(nfft, s.Length / frames);
        var kLo = Math.Max(1, (int)Math.Floor(fLo * nfft / rate));
        var kHi = Math.Min(nfft / 2 - 1, (int)Math.Ceiling(fHi * nfft / rate));
        if (kHi < kLo) return -120.0;

        for (var f = 0; f < frames; f++)
        {
            var off = f * stride;
            if (off + nfft > s.Length) break;
            double frameEnergy = 0;
            for (var k = kLo; k <= kHi; k++)
            {
                double re = 0, im = 0;
                var w = 2.0 * Math.PI * k / nfft;
                for (var n = 0; n < nfft; n++)
                {
                    var x = s[off + n] * (0.5 - 0.5 * Math.Cos(2.0 * Math.PI * n / (nfft - 1)));
                    re += x * Math.Cos(w * n);
                    im -= x * Math.Sin(w * n);
                }
                frameEnergy += (re * re + im * im) / (nfft * nfft);
            }
            total += frameEnergy;
            bins++;
        }

        var avg = bins > 0 ? total / bins : 0;
        return avg <= 1e-12 ? -120.0 : 10.0 * Math.Log10(avg);
    }

    private static void WriteWav(string path, float[] samples, int rate)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 1));
        writer.WriteSamples(samples, 0, samples.Length);
    }

    private static T Pct<T>(T[] sorted, int pct)
    {
        var idx = Math.Clamp((int)Math.Round((pct / 100.0) * (sorted.Length - 1)), 0, sorted.Length - 1);
        return sorted[idx];
    }
}
