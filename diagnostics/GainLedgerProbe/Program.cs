using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using VoiceClean.Audio.Com;
using VoiceClean.Audio.Engine;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;

namespace GainLedgerProbe;

internal static class Program
{
    private static void Main()
    {
        Console.WriteLine("=== VOICECLEAN READ-ONLY GAIN LEDGER ===");
        using var en = new MMDeviceEnumerator();

        Console.WriteLine("\n--- 1. OS Default Endpoints ---");
        foreach (var flow in new[] { DataFlow.Capture, DataFlow.Render })
        {
            foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
            {
                try
                {
                    using var d = en.GetDefaultAudioEndpoint(flow, role);
                    Console.WriteLine($"  {flow,-7} {role,-14}: {d.FriendlyName}");
                }
                catch (Exception ex) { Console.WriteLine($"  {flow,-7} {role,-14}: <none> {ex.Message}"); }
            }
        }

        Console.WriteLine("\n--- 2. ALL Active Endpoint Volumes, dB, Balance & Mutes ---");
        foreach (var flow in new[] { DataFlow.Capture, DataFlow.Render })
        {
            Console.WriteLine($"\n[{flow}]");
            using var col = en.EnumerateAudioEndPoints(flow, DeviceState.Active);
            foreach (var d in col)
            {
                using (d)
                {
                    var name = d.FriendlyName;
                    var iface = TryGetProp(d, DevicePropertyKeys.DeviceInterfaceId);
                    var isHfp = DeviceClassification.IsBluetoothHandsFree(name, iface);
                    int sr = 0, ch = 0, bits = 0;
                    try { using var ac = d.CreateAudioClient(); var mf = ac.MixFormat; sr = mf.SampleRate; ch = mf.Channels; bits = mf.BitsPerSample; } catch { }
                    string volStr = "?";
                    try
                    {
                        var ev = d.AudioEndpointVolume;
                        var chStr = "";
                        try
                        {
                            var parts = new List<string>();
                            for (var c = 0; c < ev.Channels.Count; c++)
                                parts.Add($"ch{c}={ev.Channels[c].VolumeLevelScalar * 100:F0}%({ev.Channels[c].VolumeLevel:+0.0;-0.0;0.0}dB)");
                            chStr = string.Join(" ", parts);
                        }
                        catch { }
                        volStr = $"Master={ev.MasterVolumeLevelScalar * 100:F1}% ({ev.MasterVolumeLevel:+0.0;-0.0;0.0} dB) | Mute={ev.Mute} | Range=[{ev.VolumeRange.MinDecibels:F1}..{ev.VolumeRange.MaxDecibels:F1} dB] | {chStr}";
                    }
                    catch (Exception ex) { volStr = $"ERR: {ex.Message}"; }

                    Console.WriteLine($"  {(isHfp ? "[HFP]" : "     ")} {name} [{sr} Hz, {ch}ch, {bits}-bit]");
                    Console.WriteLine($"        {volStr}");

                    // Check AudioSessionManager2 per-app volumes & mutes
                    try
                    {
                        var sm = d.AudioSessionManager;
                        var sessions = sm.Sessions;
                        for (var i = 0; i < sessions.Count; i++)
                        {
                            var s = sessions[i];
                            if (s.State == AudioSessionState.AudioSessionStateExpired) continue;
                            var pid = (int)s.GetProcessID;
                            var procName = pid == 0 ? "SystemSounds" : TryProcName(pid);
                            var vol = s.SimpleAudioVolume.Volume * 100f;
                            var mute = s.SimpleAudioVolume.Mute;
                            var state = s.State.ToString().Replace("AudioSessionState", "");
                            if (state == "Active" || vol < 99.5f || mute || procName.Contains("VoiceClean", StringComparison.OrdinalIgnoreCase) || procName.Contains("chrome", StringComparison.OrdinalIgnoreCase) || procName.Contains("edge", StringComparison.OrdinalIgnoreCase))
                            {
                                Console.WriteLine($"        Session: pid={pid} ({procName}) | State={state} | Vol={vol:F0}% | Mute={mute} | Display='{s.DisplayName}'");
                            }
                        }
                    }
                    catch (InvalidOperationException) { /* empty session collection in NAudio 3.x */ }
                    catch (Exception ex) { Console.WriteLine($"        Sessions ERR: {ex.GetType().Name}: {ex.Message}"); }
                }
            }
        }

        Console.WriteLine("\n--- 3. AdaptiveGainCompressor + VoiceClarityChain Exact Gain Sweep (boost = 1.0) ---");
        Console.WriteLine("  Level(RMS)  | Mode    | Rate  | PreRMS  | PostRMS | AppGain | Min/Med/Max InstGain (dB) | LimPeak");
        foreach (var (label, amp) in new[] {
            ("-40 dBFS", 0.01414f),
            ("-37 dBFS", 0.01997f),
            ("-33 dBFS", 0.03165f),
            ("-24 dBFS", 0.08921f),
            ("-18 dBFS", 0.17800f),
            ("-14 dBFS", 0.28210f),
        })
        {
            foreach (var (modeName, isHfp, rate) in new[] {
                ("NonHFP", false, 48_000),
                ("HFP   ", true, 16_000),
                ("In48k ", false, 48_000),
            })
            {
                if (modeName == "In48k ") continue; // identical to NonHFP
                var sig = new float[rate];
                for (var i = 0; i < sig.Length; i++) sig[i] = amp * MathF.Sin(2f * MathF.PI * 500f * i / rate);
                var agc = new AdaptiveGainCompressor();
                agc.Configure(rate, isHfp);
                var gainsDb = new List<double>(rate / 2);
                var startSteady = rate / 2;
                var agcBuf = sig.ToArray();
                for (var i = 0; i < agcBuf.Length; i++)
                {
                    agc.ProcessInPlace(agcBuf.AsSpan(i, 1), 1.0f);
                    if (i >= startSteady) gainsDb.Add(20.0 * Math.Log10(Math.Max(agc.LastAppliedGain, 1e-6f)));
                }
                gainsDb.Sort();

                var chainBuf = sig.ToArray();
                var dc = new DcBlocker(); dc.Configure(rate, 15.0);
                var hpf = new BiquadFilter(); hpf.ConfigureHighPass(rate, VoiceClarityChain.DefaultHpfCutoffHz);
                var ch = new VoiceClarityChain(); ch.Configure(rate, 1.0f, includeInternalHpf: false, isBluetoothHfp: isHfp);
                dc.ProcessInPlace(chainBuf); hpf.ProcessInPlace(chainBuf); ch.ProcessInPlace(chainBuf, 1.0f);

                var preRms = RmsDb(sig.AsSpan(startSteady));
                var postRms = RmsDb(chainBuf.AsSpan(startSteady));
                var postPeak = PeakDb(chainBuf.AsSpan(startSteady));
                Console.WriteLine($"  {label,-11} | {modeName} | {rate/1000,2}kHz | {preRms,7:F2} | {postRms,7:F2} | {postRms - preRms,+6:F2}  | {gainsDb[0],+5:F2} / {gainsDb[gainsDb.Count/2],+5:F2} / {gainsDb[^1],+5:F2}   | {postPeak:F2}");
            }
        }

        Console.WriteLine("\n--- 4. ChannelTools.NormalizeAndDownmixToMono Stereo 48 kHz Check ---");
        TestStereoCase("Identical L=R (0.5)", 0.5f, 0.5f);
        TestStereoCase("Left only (L=0.5, R=0)", 0.5f, 0.0f);
        TestStereoCase("Panned (L=0.5, R=0.25)", 0.5f, 0.25f);
        TestStereoCase("Out-of-phase (L=0.5, R=-0.5)", 0.5f, -0.5f);

        // Quick 4s check of live speech-like crest factor (12 dB crest!) through AdaptiveGainCompressor
        Console.WriteLine("\n--- 5. Realistic Speech Crest (~12 dB crest, -33 / -37 / -40 dBFS RMS) ---");
        foreach (var targetRmsDb in new[] { -40.0, -37.0, -33.0, -24.0, -18.0, -14.0 })
        {
            var rate = 16_000;
            var targetRms = Math.Pow(10.0, targetRmsDb / 20.0);
            // Modulated tone bursts (12 dB crest proxy: peak = 4 * rms)
            var s = new float[rate * 2];
            for (var i = 0; i < s.Length; i++)
            {
                var env = 0.5 + 0.5 * Math.Sin(2.0 * Math.PI * 3.5 * i / rate);
                env = env * env; // sharper peaks -> higher crest
                s[i] = (float)(env * Math.Sin(2.0 * Math.PI * 420.0 * i / rate));
            }
            var curRms = Math.Sqrt(s.Sum(x => (double)x * x) / s.Length);
            var scale = (float)(targetRms / curRms);
            for (var i = 0; i < s.Length; i++) s[i] *= scale;

            foreach (var isHfp in new[] { false, true })
            {
                var buf = s.ToArray();
                var ch = new VoiceClarityChain();
                ch.Configure(rate, 1.0f, includeInternalHpf: false, isBluetoothHfp: isHfp);
                ch.ProcessInPlace(buf, 1.0f);
                var pre = RmsDb(s.AsSpan(rate));
                var post = RmsDb(buf.AsSpan(rate));
                var pk = PeakDb(buf.AsSpan(rate));
                Console.WriteLine($"  RMS={targetRmsDb,5:F0} dBFS | isHfp={isHfp,-5} | Pre={pre:F2} -> Post={post:F2} (Δ={post - pre:+0.00;-0.00} dB, PostPeak={pk:F2} dBFS)");
            }
        }
    }

    private static void TestStereoCase(string label, float l, float r)
    {
        var raw = new float[480 * 2];
        for (var i = 0; i < 480; i++)
        {
            var w = MathF.Sin(2f * MathF.PI * 440f * i / 48_000f);
            raw[i * 2] = l * w;
            raw[i * 2 + 1] = r * w;
        }
        var bytes = new byte[raw.Length * 4];
        Buffer.BlockCopy(raw, 0, bytes, 0, bytes.Length);
        var mono = new float[480];
        ChannelTools.NormalizeAndDownmixToMono(bytes, SampleFormatKind.IeeeFloat32, 2, false, mono, out var silentSec);
        Console.WriteLine($"  {label,-28}: monoRMS={RmsDb(mono):F2} dBFS (L={20*Math.Log10(Math.Max(Math.Abs(l)*0.7071,1e-9)):F2}) | silentSecondary={silentSec}");
    }

    private static string? TryGetProp(MMDevice d, PropertyKey key)
    {
        try { return d.Properties.Contains(key) ? d.Properties[key].Value?.ToString() : null; }
        catch { return null; }
    }

    private static string TryProcName(int pid)
    {
        try { return Process.GetProcessById(pid).ProcessName; }
        catch { return $"pid:{pid}"; }
    }

    private static double RmsDb(ReadOnlySpan<float> s)
    {
        double ss = 0;
        for (var i = 0; i < s.Length; i++) ss += (double)s[i] * s[i];
        var rms = s.Length > 0 ? Math.Sqrt(ss / s.Length) : 0;
        return rms <= 1e-9 ? -120 : 20 * Math.Log10(rms);
    }

    private static double PeakDb(ReadOnlySpan<float> s)
    {
        float p = 0;
        for (var i = 0; i < s.Length; i++) { var a = MathF.Abs(s[i]); if (a > p) p = a; }
        return p <= 1e-9 ? -120 : 20 * Math.Log10(p);
    }
}
