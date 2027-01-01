using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceClean.Audio.Engine;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;

namespace CableGapCheck;

internal static class Program
{
    private static async Task Main()
    {
        using var en = new MMDeviceEnumerator();
        using var col = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        MMDevice? bt = null, cable = null;
        foreach (var d in col)
        {
            if (DeviceClassification.IsBluetoothHandsFree(d.FriendlyName)) bt = d;
            else if (DeviceClassification.IsVbCableOutput(d.FriendlyName)) cable = d;
            else d.Dispose();
        }
        if (bt is null || cable is null) { Console.WriteLine("Need both BT HFP and CABLE Output active."); return; }
        using var btDev = bt;
        using var cabDev = cable;

        var btSamples = new List<float>(16_000 * 5);
        var cabSamples = new List<float>(48_000 * 5);
        var btScratch = new float[8192];
        var cabScratch = new float[16384];
        int btDisc = 0, cabDisc = 0;

        using var btRec = await new WasapiRecorderBuilder().WithDevice(btDev).WithSharedMode().WithEventSync().WithBufferLength(20).BuildAsync();
        using var cabRec = await new WasapiRecorderBuilder().WithDevice(cabDev).WithSharedMode().WithEventSync().WithBufferLength(10).BuildAsync();
        var btKind = WaveFormatHelper.GetSampleFormatKind(btRec.WaveFormat);
        var cabKind = WaveFormatHelper.GetSampleFormatKind(cabRec.WaveFormat);
        var g1 = new object(); var g2 = new object();

        btRec.DataAvailable += (b, f, _, _) =>
        {
            if (b.IsEmpty) return;
            lock (g1)
            {
                if (f.HasFlag(AudioClientBufferFlags.DataDiscontinuity)) btDisc++;
                var n = ChannelTools.NormalizeAndDownmixToMono(b, btKind, btRec.WaveFormat.Channels, f.HasFlag(AudioClientBufferFlags.Silent), btScratch, out _);
                for (var i = 0; i < n; i++) btSamples.Add(btScratch[i]);
            }
        };
        cabRec.DataAvailable += (b, f, _, _) =>
        {
            if (b.IsEmpty) return;
            lock (g2)
            {
                if (f.HasFlag(AudioClientBufferFlags.DataDiscontinuity)) cabDisc++;
                var n = ChannelTools.NormalizeAndDownmixToMono(b, cabKind, cabRec.WaveFormat.Channels, f.HasFlag(AudioClientBufferFlags.Silent), cabScratch, out _);
                for (var i = 0; i < n; i++) cabSamples.Add(cabScratch[i]);
            }
        };

        btRec.StartRecording();
        cabRec.StartRecording();
        await Task.Delay(4000);
        btRec.StopRecording();
        cabRec.StopRecording();
        await btRec.DisposeAsync();
        await cabRec.DisposeAsync();

        // Also check BT interface ID & container info
        Console.WriteLine($"BT Endpoint: {btDev.FriendlyName} | {btRec.WaveFormat.SampleRate} Hz, {btRec.WaveFormat.Channels}ch | Disc={btDisc}");
        Console.WriteLine($"CABLE Out:   {cabDev.FriendlyName} | {cabRec.WaveFormat.SampleRate} Hz, {cabRec.WaveFormat.Channels}ch | Disc={cabDisc}");

        ReportZeroRuns("BT HFP RAW", btSamples.ToArray(), btRec.WaveFormat.SampleRate);
        ReportZeroRuns("CABLE Output (VoiceClean LIVE)", cabSamples.ToArray(), cabRec.WaveFormat.SampleRate);

        // Also inspect active VoiceClean log file tail!
        var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoiceClean", "logs");
        if (Directory.Exists(logDir))
        {
            var latest = Directory.GetFiles(logDir, "*.log").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (latest is not null)
            {
                Console.WriteLine($"\n--- Latest VoiceClean log tail ({Path.GetFileName(latest)}) ---");
                foreach (var line in File.ReadAllLines(latest).TakeLast(20))
                    Console.WriteLine("  " + line);
            }
        }
        // Check settings.json (read-only) to confirm exact live toggle/slider/tier values
        var settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoiceClean", "settings.json");
        if (File.Exists(settingsPath))
        {
            Console.WriteLine("\n--- settings.json (read-only) ---");
            Console.WriteLine(File.ReadAllText(settingsPath));
        }
    }

    private static void ReportZeroRuns(string label, float[] s, int rate)
    {
        double ss = 0; float pk = 0;
        var runs = new List<(double StartMs, double LenMs)>();
        int cur = 0, curStart = 0;
        int minRun = Math.Max(8, rate / 1000);
        for (var i = 0; i < s.Length; i++)
        {
            ss += (double)s[i] * s[i];
            var a = MathF.Abs(s[i]);
            if (a > pk) pk = a;
            if (a <= 1e-6f) { if (cur == 0) curStart = i; cur++; }
            else
            {
                if (cur >= minRun) runs.Add((1000.0 * curStart / rate, 1000.0 * cur / rate));
                cur = 0;
            }
        }
        if (cur >= minRun) runs.Add((1000.0 * curStart / rate, 1000.0 * cur / rate));
        var rms = s.Length > 0 ? Math.Sqrt(ss / s.Length) : 0;
        var rmsDb = rms <= 1e-9 ? -120 : 20 * Math.Log10(rms);
        var pkDb = pk <= 1e-9 ? -120 : 20 * Math.Log10(pk);
        Console.WriteLine($"\n[{label}] len={s.Length / (double)rate:F2}s, RMS={rmsDb:F2} dBFS, Peak={pkDb:F2} dBFS, ZeroRuns>=1ms={runs.Count}");
        if (runs.Count > 0)
        {
            var lens = runs.Select(r => r.LenMs).OrderBy(x => x).ToArray();
            Console.WriteLine($"  Run lengths ms: min={lens[0]:F1}, median={lens[lens.Length / 2]:F1}, max={lens[^1]:F1}, totalZeroMs={lens.Sum():F1} ms ({100 * lens.Sum() / (1000.0 * s.Length / rate):F1}% of signal!)");
            Console.WriteLine("  First 15 runs (start@len ms): " + string.Join(", ", runs.Take(15).Select(r => $"{r.StartMs:F0}@{r.LenMs:F1}")));
        }
    }
}
