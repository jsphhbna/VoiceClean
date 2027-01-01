using VoiceClean.Core.Buffers;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class DspAndAlignmentTests
{
    [Fact]
    public void HighPassFilter_Attenuates30HzRumble_AndPreservesVocalFundamentals()
    {
        const int rate = 48_000;
        var hpf = new BiquadFilter();
        hpf.ConfigureHighPass(rate, cutoffHz: VoiceClarityChain.DefaultHpfCutoffHz);

        var rumble30Rms = MeasureSteadyRms(hpf, rate, 30.0);
        hpf.Reset();
        var bass120Rms = MeasureSteadyRms(hpf, rate, 120.0);
        hpf.Reset();
        var bass160Rms = MeasureSteadyRms(hpf, rate, 160.0);
        hpf.Reset();
        var mid1000Rms = MeasureSteadyRms(hpf, rate, 1000.0);

        Assert.True(rumble30Rms < 0.16f, $"Expected strong 30 Hz rumble attenuation, got RMS {rumble30Rms}");
        Assert.True(bass120Rms > 0.63f, $"Expected 120 Hz vocal body preserved, got RMS {bass120Rms}");
        Assert.True(bass160Rms > 0.67f, $"Expected 160 Hz vocal warmth preserved, got RMS {bass160Rms}");
        Assert.True(mid1000Rms > 0.70f, $"Expected 1 kHz passband intact, got RMS {mid1000Rms}");
    }

    [Fact]
    public void VoiceClarityChain_ZeroBoost_IsCleanUnity()
    {
        const int rate = 48_000;
        var chain = new VoiceClarityChain();
        chain.Configure(rate, boostAmount: 0.0f);

        var buf = MakeSine(rate, 420f, 0.25f, rate / 2);
        var inRms = ComputeRms(buf.AsSpan(buf.Length / 2));
        chain.ProcessInPlace(buf, boostAmount: 0.0f);
        var outRms = ComputeRms(buf.AsSpan(buf.Length / 2));

        Assert.InRange(outRms / inRms, 0.98f, 1.02f);
        var expectedCeiling = MathF.Pow(10.0f, VoiceClarityChain.CleanLimiterCeilingDb / 20.0f);
        Assert.InRange(chain.LimiterCeiling, expectedCeiling - 1e-4f, expectedCeiling + 1e-4f);
    }

    [Fact]
    public void VoiceClarityChain_AddsClarityAirAt48k_AndBypassesAirShelfAt16kPhysics()
    {
        // 48 kHz: 0% boost is flat on 11 kHz; 75% FxSound Max adds +3.0 dB air shelf > 200 Hz warmth bell
        var flat48 = new VoiceClarityChain();
        flat48.Configure(48_000, boostAmount: 0.0f);
        var max48 = new VoiceClarityChain();
        max48.Configure(48_000, boostAmount: 0.75f);

        var airFlat = MakeSine(48_000, 11_000f, 0.12f, 24_000);
        var airBoost = airFlat.ToArray();
        var rawAirRms = ComputeRms(airFlat.AsSpan(12_000));
        flat48.ProcessInPlace(airFlat, 0.0f);
        max48.ProcessInPlace(airBoost, 0.75f);

        Assert.InRange(ComputeRms(airFlat.AsSpan(12_000)) / rawAirRms, 0.98f, 1.02f);
        var airLiftDb = 20.0 * Math.Log10(ComputeRms(airBoost.AsSpan(12_000)) / ComputeRms(airFlat.AsSpan(12_000)));

        flat48.Reset();
        max48.Reset();
        var bassFlat = MakeSine(48_000, 160f, 0.12f, 24_000);
        var bassBoost = bassFlat.ToArray();
        flat48.ProcessInPlace(bassFlat, 0.0f);
        max48.ProcessInPlace(bassBoost, 0.75f);
        var bassLiftDb = 20.0 * Math.Log10(ComputeRms(bassBoost.AsSpan(12_000)) / ComputeRms(bassFlat.AsSpan(12_000)));
        Assert.True(airLiftDb > bassLiftDb + 1.5, $"Expected airy 48 kHz balance: air +{airLiftDb:F2} dB vs bass +{bassLiftDb:F2} dB");

        // 16 kHz (strictly Nyquist-based physics, zero device-type flag): 6.5 kHz has NO air-shelf boost relative to 1 kHz
        var chain16 = new VoiceClarityChain();
        chain16.Configure(16_000, boostAmount: 0.75f, includeInternalHpf: false);
        var mid16 = MakeSine(16_000, 1_000f, 0.10f, 8_000);
        chain16.ProcessInPlace(mid16, 0.75f);
        var midRms = ComputeRms(mid16.AsSpan(4_000));

        chain16.Reset();
        var hi16 = MakeSine(16_000, 6_500f, 0.10f, 8_000);
        chain16.ProcessInPlace(hi16, 0.75f);
        var hiRms = ComputeRms(hi16.AsSpan(4_000));
        var hiTiltDb = 20.0 * Math.Log10(hiRms / midRms);
        Assert.InRange(hiTiltDb, -0.5, 0.5);
    }

    [Fact]
    public void VoiceClarityChain_AppliesGentle320HzDeMudDip_At75Pct_AndFlatAt0Pct()
    {
        const int rate = 48_000;
        var flatChain = new VoiceClarityChain();
        flatChain.Configure(rate, boostAmount: 0.0f);
        var boostChain = new VoiceClarityChain();
        boostChain.Configure(rate, boostAmount: 0.75f);

        var mudFlat = MakeSine(rate, 320f, 0.10f, rate / 2);
        var mudBoost = mudFlat.ToArray();
        var midFlat = MakeSine(rate, 1_000f, 0.10f, rate / 2);
        var midBoost = midFlat.ToArray();

        flatChain.ProcessInPlace(mudFlat, 0.0f);
        boostChain.ProcessInPlace(mudBoost, 0.75f);

        flatChain.Reset();
        boostChain.Reset();
        flatChain.ProcessInPlace(midFlat, 0.0f);
        boostChain.ProcessInPlace(midBoost, 0.75f);

        var mudDeltaDb = 20.0 * Math.Log10(ComputeRms(mudBoost.AsSpan(rate / 4)) / ComputeRms(mudFlat.AsSpan(rate / 4)));
        var midDeltaDb = 20.0 * Math.Log10(ComputeRms(midBoost.AsSpan(rate / 4)) / ComputeRms(midFlat.AsSpan(rate / 4)));
        Assert.True(mudDeltaDb < midDeltaDb - 0.5, $"Expected 320 Hz de-mud dip below 1 kHz: mud={mudDeltaDb:F2}, mid={midDeltaDb:F2}");
    }

    [Fact]
    public void UniversalVoiceBoost_75PctCleanFxSoundMax_And_100PctOverdrive_AllRatesAndInbound()
    {
        var ceilingClean = MathF.Pow(10.0f, VoiceClarityChain.CleanLimiterCeilingDb / 20.0f);
        var ceilingOver = MathF.Pow(10.0f, VoiceClarityChain.OverdriveLimiterCeilingDb / 20.0f);

        foreach (var rate in new[] { 16_000, 48_000 })
        {
            // 1. 75% FxSound Max on quiet (-33.65 dBFS) and normal (-20.65 dBFS) speech
            var qRaw = MakeCrest12Speech(rate, -33.0, 5.0);
            var qProc = qRaw.ToArray();
            var qChain = new VoiceClarityChain();
            qChain.Configure(rate, 0.75f, includeInternalHpf: false, isInbound: false);
            qChain.ProcessInPlace(qProc, 0.75f);
            var qOutDb = 20.0 * Math.Log10(ComputeRms(qProc.AsSpan(rate * 4)));
            Assert.True(qOutDb >= -12.5, $"[{rate} Hz] Expected 75% -33 dBFS >= -12.5 dBFS, got {qOutDb:F2}");
            Assert.All(qProc, s => Assert.InRange(s, -ceilingClean - 1e-5f, ceilingClean + 1e-5f));

            var nRaw = MakeCrest12Speech(rate, -20.0, 5.0);
            var nProc = nRaw.ToArray();
            var nChain = new VoiceClarityChain();
            nChain.Configure(rate, 0.75f, includeInternalHpf: false, isInbound: false);
            nChain.ProcessInPlace(nProc, 0.75f);
            var nOutDb = 20.0 * Math.Log10(ComputeRms(nProc.AsSpan(rate * 4)));
            Assert.InRange(nOutDb, -11.5, -8.5);
            Assert.All(nProc, s => Assert.InRange(s, -ceilingClean - 1e-5f, ceilingClean + 1e-5f));

            // 2. Clean low THD on -12 dBFS 1 kHz sine at 75% (pre-shaver linear below -6 dBFS)
            var sineChain = new VoiceClarityChain();
            sineChain.Configure(rate, 0.75f, includeInternalHpf: false, isInbound: false);
            var cleanSine = MakeSine(rate, 1_000f, 0.251f * MathF.Sqrt(2f), rate * 3); // -12 dBFS RMS, settled
            sineChain.ProcessInPlace(cleanSine, 0.75f);
            var thd = ComputeSingleToneThd(cleanSine.AsSpan(rate * 2), rate, 1_000.0);
            Assert.True(thd < 0.03, $"[{rate} Hz] Expected clean THD < 3% on -12 dBFS sine @ 75%, got {thd:P2}");

            // 3. Rock-steady 5 Hz & 12 Hz wobble (< 0.5 dB swing) at 75% and 100%
            foreach (var modHz in new[] { 5.0, 12.0 })
            {
                var comp = new AdaptiveGainCompressor();
                comp.Configure(rate, isInbound: false);
                var m = MakeCrest12Speech(rate, -25.0, 5.0, modHz);
                comp.ProcessInPlace(m.AsSpan(0, rate * 4), 1.0f);
                float mn = float.MaxValue, mx = float.MinValue;
                for (var i = rate * 4; i < m.Length; i++)
                {
                    comp.ProcessInPlace(m.AsSpan(i, 1), 1.0f);
                    var g = 20f * MathF.Log10(MathF.Max(comp.LastAppliedGain, 1e-6f));
                    if (g < mn) mn = g;
                    if (g > mx) mx = g;
                }

                Assert.True(mx - mn < 0.5f, $"[{rate} Hz] Expected < 0.5 dB swing @ {modHz} Hz, got {mx - mn:F3} dB");
            }

            // 4. Noise floor (-60 dBFS) stays tucked (never boosted!)
            var noise = MakeSine(rate, 300f, 0.00141f, rate * 2);
            var rawNoiseRms = ComputeRms(noise.AsSpan(rate));
            var noiseChain = new VoiceClarityChain();
            noiseChain.Configure(rate, 1.0f, includeInternalHpf: false, isInbound: false);
            noiseChain.ProcessInPlace(noise, 1.0f);
            var noiseDeltaDb = 20.0 * Math.Log10(ComputeRms(noise.AsSpan(rate)) / rawNoiseRms);
            Assert.True(noiseDeltaDb <= 0.1, $"[{rate} Hz] Expected -60 dBFS noise floor tucked, got {noiseDeltaDb:+0.00;-0.00} dB");

            // 5. 100% Full-Send Overdrive is measurably louder (~ -6..-2.5 dBFS RMS) and safely <= -0.1 dBFS
            var oRaw = MakeCrest12Speech(rate, -20.0, 5.0);
            var oProc = oRaw.ToArray();
            var oChain = new VoiceClarityChain();
            oChain.Configure(rate, 1.0f, includeInternalHpf: false, isInbound: false);
            oChain.ProcessInPlace(oProc, 1.0f);
            var oOutDb = 20.0 * Math.Log10(ComputeRms(oProc.AsSpan(rate * 4)));
            Assert.True(oOutDb > nOutDb + 2.5, $"[{rate} Hz] Expected 100% Overdrive >> 75% Max: over={oOutDb:F2} vs max={nOutDb:F2}");
            Assert.InRange(oOutDb, -6.8, -2.5);
            foreach (var s in oProc)
            {
                Assert.True(float.IsFinite(s));
                Assert.InRange(s, -ceilingOver - 1e-5f, ceilingOver + 1e-5f);
            }
        }

        // 6. Inbound 48 kHz: 75% clean loud, 100% louder overdrive without NaN/Inf
        var inRaw = MakeCrest12Speech(48_000, -14.0, 4.0);
        var in75 = inRaw.ToArray();
        var inChain75 = new VoiceClarityChain();
        inChain75.Configure(48_000, 0.75f, includeInternalHpf: false, isInbound: true);
        inChain75.ProcessInPlace(in75, 0.75f);
        var in75Db = 20.0 * Math.Log10(ComputeRms(in75.AsSpan(48_000 * 3)));
        Assert.InRange(in75Db, -12.0, -8.5);
        Assert.All(in75, s => Assert.InRange(s, -ceilingClean - 1e-5f, ceilingClean + 1e-5f));

        var in100 = inRaw.ToArray();
        var inChain100 = new VoiceClarityChain();
        inChain100.Configure(48_000, 1.0f, includeInternalHpf: false, isInbound: true);
        inChain100.ProcessInPlace(in100, 1.0f);
        var in100Db = 20.0 * Math.Log10(ComputeRms(in100.AsSpan(48_000 * 3)));
        Assert.True(in100Db > in75Db + 1.5, $"Expected Inbound 100% > 75%: {in100Db:F2} vs {in75Db:F2}");
        Assert.All(in100, s => Assert.InRange(s, -ceilingOver - 1e-5f, ceilingOver + 1e-5f));
    }

    [Theory]
    [InlineData(16_000)]
    [InlineData(48_000)]
    public void PacketDropConcealer_FillsSudden10msHoleMidSpeech_AndLeavesGenuineSilenceZero(int rate)
    {
        var concealer = new PacketDropConcealer();
        concealer.Configure(rate);
        Assert.Equal((int)Math.Round(rate * 0.004), concealer.DetectionDelaySamples);

        // Genuine silence stays bit-exact 0.0f
        var silence = new float[rate / 2];
        concealer.ProcessInPlace(silence);
        Assert.All(silence, s => Assert.Equal(0.0f, s));

        // Sudden 10 ms exact-zero hole mid-speech is concealed without >= 1 ms gap
        concealer.Reset();
        var speech = MakeSine(rate, 300f, 0.15f, rate / 2);
        var dropStart = rate / 4;
        var dropLen = rate / 100; // 10 ms
        Array.Clear(speech, dropStart, dropLen);
        concealer.ProcessInPlace(speech);

        var maxZeroRun = 0;
        var run = 0;
        for (var i = dropStart; i < dropStart + dropLen + concealer.DetectionDelaySamples; i++)
        {
            if (MathF.Abs(speech[i]) < 1e-6f)
            {
                run++;
                if (run > maxZeroRun) maxZeroRun = run;
            }
            else
            {
                run = 0;
            }
        }

        Assert.True(maxZeroRun < Math.Max(16, rate / 1000), $"[{rate} Hz] Expected 10 ms hole concealed, got maxZeroRun={maxZeroRun}");

        // Genuine silence after speech fades cleanly to exact 0.0f past 15 ms
        concealer.Reset();
        var tail = new float[rate / 2];
        var speechEnd = rate / 4;
        for (var i = 0; i < speechEnd; i++) tail[i] = 0.15f * MathF.Sin(2f * MathF.PI * 300f * i / rate);
        concealer.ProcessInPlace(tail);
        var silenceCheckStart = speechEnd + concealer.DetectionDelaySamples + (rate / 50); // +20 ms after speech
        for (var i = silenceCheckStart; i < tail.Length; i++)
        {
            Assert.Equal(0.0f, tail[i]);
        }
    }

    [Fact]
    public void SilenceIdleGate_SkipsAfter280ms_AndWakesImmediatelyOnFirstActiveFrame()
    {
        var gate = new SilenceIdleGate(silenceHoldSeconds: 0.280);
        var silentFrame = new float[480]; // 10 ms @ 48 kHz (exact digital silence)
        Array.Fill(silentFrame, 0.0001f); // -80 dBFS < -65 dBFS

        var runCount = 0;
        var skipCount = 0;
        for (var i = 0; i < 150; i++) // 1.5 s silence
        {
            if (gate.ShouldRunInference(silentFrame, 0.010, out _)) runCount++;
            else skipCount++;
        }

        // First ~28 frames run during hold, then remaining ~122 frames skip ONNX completely!
        Assert.InRange(runCount, 27, 29);
        Assert.InRange(skipCount, 121, 123);
        Assert.True(gate.IsIdle);

        // First active speech frame wakes immediately on frame #0 (zero clipped onset!)
        var active = MakeSine(48_000, 400f, 0.05f, 480);
        Assert.True(gate.ShouldRunInference(active, 0.010, out var wokeFromLongIdle));
        Assert.True(wokeFromLongIdle);
        Assert.False(gate.IsIdle);
    }

    [Fact]
    public void Crossfader_ZeroDryBypass_50PctAligned_And100PctPureWet()
    {
        var xf = new Crossfader();
        xf.Configure(48_000, 10.0);
        xf.SnapTo(true);

        var dry = new float[100];
        var wet = new float[100];
        Array.Fill(dry, 0.8f);
        Array.Fill(wet, 0.2f);
        xf.BlendInPlace(dry, wet, staticWetMix: 0.0f);
        Assert.All(wet, s => Assert.Equal(0.8f, s, 6));

        Array.Fill(wet, 0.2f);
        xf.BlendInPlace(dry, wet, staticWetMix: 0.5f);
        Assert.All(wet, s => Assert.Equal(0.5f, s, 6));

        Array.Fill(wet, 0.2f);
        xf.BlendInPlace(dry, wet, staticWetMix: 1.0f);
        Assert.All(wet, s => Assert.Equal(0.2f, s, 6));
    }

    [Fact]
    public void DcBlocker_RemovesDcOffset_AndPreserves150HzVoice()
    {
        const int rate = 48_000;
        var dc = new DcBlocker();
        dc.Configure(rate, cutoffHz: 15.0);

        var buf = new float[rate];
        for (var i = 0; i < buf.Length; i++)
        {
            buf[i] = 0.35f + (0.25f * MathF.Sin(2f * MathF.PI * 150f * i / rate));
        }

        dc.ProcessInPlace(buf);
        var tail = buf.AsSpan(rate / 2);
        Assert.InRange(tail.ToArray().Average(), -0.01f, 0.01f);
        Assert.InRange(ComputeRms(tail), 0.16f, 0.19f);
    }

    [Fact]
    public void UnderrunFader_FadesOutAndInOver3ms_AndIsBitExactNoOpWhenNormal()
    {
        const int rate = 48_000;
        const int ch = 2;
        var fader = new UnderrunFader(rate, fadeMs: 3.0);
        Assert.Equal(144, fader.FadeFrames);

        var normal = new float[480 * ch];
        for (var i = 0; i < normal.Length; i++) normal[i] = MathF.Sin(i * 0.05f);
        var orig = normal.ToArray();
        fader.ApplyInterleaved(normal, normal.Length, ch);
        Assert.Equal(orig, normal);

        var buf = new float[480 * ch];
        Array.Fill(buf, 0.8f);
        fader.ApplyInterleaved(buf, validFloats: 256 * ch, channels: ch);
        Assert.True(fader.InUnderrun);
        Assert.True(buf[255 * ch] < 0.02f);
        Assert.Equal(0.0f, buf[256 * ch], 6);

        Array.Fill(buf, 0.8f);
        fader.ApplyInterleaved(buf, validFloats: 480 * ch, channels: ch);
        Assert.False(fader.InUnderrun);
        Assert.True(buf[0] < 0.02f);
        Assert.Equal(0.8f, buf[200 * ch], 4);
    }

    [Fact]
    public void LookaheadLimiter_LimitsHotTransientCleanly_WithLowDistortionAndNoFlatTops()
    {
        const int rate = 48_000;
        var limiter = new BrickwallLimiter(ceilingDb: -1.5f, lookaheadMs: 4.0, holdMs: 12.0);
        limiter.Configure(rate);
        Assert.Equal(192, limiter.LookaheadSamples);
        Assert.Equal(576, limiter.HoldSamples);

        var buf = MakeSine(rate, 440f, 1.8f, rate / 4);
        limiter.ProcessInPlace(buf);

        var ceiling = limiter.Ceiling;
        var run = 0;
        var maxRun = 0;
        foreach (var s in buf)
        {
            Assert.True(float.IsFinite(s));
            Assert.InRange(s, -ceiling - 1e-6f, ceiling + 1e-6f);
            if (MathF.Abs(MathF.Abs(s) - ceiling) < 1e-4f) { if (++run > maxRun) maxRun = run; }
            else run = 0;
        }

        Assert.True(maxRun <= 3, $"Detected hard-clipped flat-top run of {maxRun} samples.");
    }

    [Fact]
    public void StereoLinkedCompressorAndLimiter_PreserveChannelRatio()
    {
        const int rate = 48_000;
        var comp = new AdaptiveGainCompressor();
        comp.Configure(rate);
        var lim = new BrickwallLimiter(-0.1f, 4.0);
        lim.Configure(rate);

        var stereo = new float[8000 * 2];
        for (var i = 0; i < 8000; i++)
        {
            var baseWave = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / rate);
            stereo[i * 2] = baseWave;
            stereo[(i * 2) + 1] = baseWave * 0.5f;
        }

        comp.ProcessInterleavedStereoInPlace(stereo, boostAmount: 0.9f);
        lim.ProcessInterleavedStereoInPlace(stereo);

        var checkedSamples = 0;
        for (var i = lim.LookaheadSamples + 100; i < 8000; i++)
        {
            var l = stereo[i * 2];
            var r = stereo[(i * 2) + 1];
            if (MathF.Abs(l) > 0.05f)
            {
                Assert.InRange(r / l, 0.495f, 0.505f);
                checkedSamples++;
            }
        }

        Assert.True(checkedSamples > 1000);
    }

    [Fact]
    public void VoiceClarityChain_EnforcesLimiterCeiling_AndSanitizesNaN()
    {
        var chain = new VoiceClarityChain();
        chain.Configure(48_000, boostAmount: 1.0f);

        var buf = new float[2048];
        for (var i = 0; i < buf.Length; i++) buf[i] = (i % 50 == 0) ? 10.0f : -10.0f;
        buf[10] = float.NaN;
        buf[20] = float.PositiveInfinity;
        buf[30] = float.NegativeInfinity;

        chain.ProcessInPlace(buf, boostAmount: 1.0f);

        foreach (var s in buf)
        {
            Assert.True(float.IsFinite(s));
            Assert.InRange(s, -chain.LimiterCeiling - 1e-6f, chain.LimiterCeiling + 1e-6f);
        }
    }

    [Fact]
    public void DelayLine_AlignsDelayedDryWithWet_PreventingCombFiltering()
    {
        const int delay = 173;
        var dryLine = new DelayLine(512, delay);
        var wetLine = new DelayLine(512, delay);
        var crossfader = new Crossfader();
        crossfader.Configure(48_000, 10.0);
        crossfader.SnapTo(true);

        var input = MakeSine(48_000, 1_000f, 0.5f, 1024);
        var dry = new float[input.Length];
        var wet = new float[input.Length];
        dryLine.ProcessBlock(input, dry);
        wetLine.ProcessBlock(input, wet);
        crossfader.BlendInPlace(dry, wet, staticWetMix: 0.5f);

        for (var i = delay; i < input.Length; i++)
        {
            Assert.Equal(dry[i], wet[i], 5);
        }
    }

    [Fact]
    public void OverloadDetector_UsesSmoothedP90_IgnoresSingleSpike_AndTriggersWithHysteresis()
    {
        var detector = new OverloadDetector(windowSeconds: 1.5, rtfTrigger: 0.75, rtfClear: 0.60, underrunTrigger: 6, warmupSeconds: 0.0);

        for (var i = 0; i < 150; i++) Assert.False(detector.RecordHop(0.01, 0.0020, 0));
        // One huge OS preemption spike must NOT trigger High CPU or blow up smoothed median
        Assert.False(detector.RecordHop(0.01, 0.0500, 0));
        Assert.InRange(detector.LastWindowMedianRtf, 0.18, 0.22);

        // Sustained high p90 >= 0.75 for >= 1.5 s triggers High CPU
        var triggered = false;
        for (var i = 0; i < 320; i++) triggered = detector.RecordHop(0.01, 0.0085, 0);
        Assert.True(triggered);
        Assert.True(detector.LastWindowP90Rtf >= 0.75);

        // Recovers cleanly once rolling p90 drops <= 0.60 for >= 1.5 s
        var cleared = true;
        for (var i = 0; i < 350; i++) cleared = detector.RecordHop(0.01, 0.0030, 0);
        Assert.False(cleared);
    }

    private static float[] MakeCrest12Speech(int sampleRate, double targetRmsDb, double seconds, double modHz = 3.5)
    {
        var s = new float[(int)(sampleRate * seconds)];
        for (var i = 0; i < s.Length; i++)
        {
            var env = 0.5 + (0.5 * Math.Sin(2.0 * Math.PI * modHz * i / sampleRate));
            env *= env;
            s[i] = (float)(env * Math.Sin(2.0 * Math.PI * 420.0 * i / sampleRate));
        }

        var rms = Math.Sqrt(s.Sum(x => (double)x * x) / s.Length);
        var scale = (float)(Math.Pow(10.0, targetRmsDb / 20.0) / rms);
        for (var i = 0; i < s.Length; i++) s[i] *= scale;
        return s;
    }

    private static double ComputeSingleToneThd(ReadOnlySpan<float> samples, int rate, double freqHz)
    {
        double c = 0, s = 0, totalE = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var t = (double)i / rate;
            var y = samples[i];
            totalE += y * y;
            c += y * Math.Cos(2.0 * Math.PI * freqHz * t);
            s += y * Math.Sin(2.0 * Math.PI * freqHz * t);
        }

        var fundE = (2.0 / samples.Length) * ((c * c) + (s * s));
        return Math.Sqrt(Math.Max(0.0, totalE - fundE) / Math.Max(fundE, 1e-12));
    }

    private static float[] MakeSine(int sampleRate, float freqHz, float amplitude, int length)
    {
        var buf = new float[length];
        for (var i = 0; i < length; i++) buf[i] = amplitude * MathF.Sin(2f * MathF.PI * freqHz * i / sampleRate);
        return buf;
    }

    private static float MeasureSteadyRms(BiquadFilter filter, int sampleRate, double freqHz)
    {
        var buf = new float[sampleRate / 2];
        for (var i = 0; i < buf.Length; i++) buf[i] = MathF.Sin((float)(2.0 * Math.PI * freqHz * i / sampleRate));
        filter.ProcessInPlace(buf);
        return ComputeRms(buf.AsSpan(buf.Length / 2));
    }

    private static float ComputeRms(ReadOnlySpan<float> samples)
    {
        double sum = 0.0;
        for (var i = 0; i < samples.Length; i++) sum += samples[i] * samples[i];
        return (float)Math.Sqrt(sum / samples.Length);
    }
}
