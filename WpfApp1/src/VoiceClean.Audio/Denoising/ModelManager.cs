using VoiceClean.Core.Abstractions;
using VoiceClean.Core.Routing;

namespace VoiceClean.Audio.Denoising;

public sealed record ModelDescriptor(
    PerformanceTier Tier,
    string FileName,
    bool IsGtcrn,
    string DisplayName,
    int? VerifiedDelaySamples,
    int OptimalNumThreads);

/// <summary>
/// Resolves local ONNX model files inside models/ and creates one on-demand
/// <see cref="SherpaOnlineDenoiser"/> instance per pipeline using each model's benchmarked optimal thread count.
/// </summary>
public sealed class ModelManager
{
    public static readonly IReadOnlyDictionary<PerformanceTier, ModelDescriptor> Models =
        new Dictionary<PerformanceTier, ModelDescriptor>
        {
            [PerformanceTier.LowCpu] = new(
                PerformanceTier.LowCpu,
                "gtcrn_simple.onnx",
                IsGtcrn: true,
                "Low CPU (GTCRN 16 kHz)",
                VerifiedDelaySamples: 0,        // Verified on real speech_with_noise.wav (corr=0.801 env / 0.756 wav)
                OptimalNumThreads: 1),          // T=1 eliminates 6.21% idle spin-wait thread; max 7.29 ms < 46% of 16 ms hop
            [PerformanceTier.Balanced] = new(
                PerformanceTier.Balanced,
                "dpdfnet2_48khz_hr.onnx",
                IsGtcrn: false,
                "Balanced (DPDFNet2 48 kHz HR)",
                VerifiedDelaySamples: 1920,     // 40.00 ms (4 frames @ 48 kHz); verified on speech_with_noise.wav
                OptimalNumThreads: 1),          // i5-8250U bench: 5.04/5.93 ms @ T=1 vs 7.92/10.41 ms @ T=2
            [PerformanceTier.High] = new(
                PerformanceTier.High,
                "dpdfnet8_48khz_hr.onnx",
                IsGtcrn: false,
                "High (DPDFNet8 48 kHz HR)",
                VerifiedDelaySamples: 1920,     // 40.00 ms (4 frames @ 48 kHz); verified on speech_with_noise.wav
                OptimalNumThreads: 1),          // i5-8250U bench: 17.39/20.78 ms (exceeds 10 ms real-time budget)
        };

    private readonly string _modelsDirectory;

    public ModelManager(string? modelsDirectory = null)
    {
        _modelsDirectory = modelsDirectory ?? ResolveDefaultModelsDirectory();
    }

    public string ModelsDirectory => _modelsDirectory;

    public string GetModelPath(PerformanceTier tier)
    {
        var descriptor = Models[tier];
        return Path.Combine(_modelsDirectory, descriptor.FileName);
    }

    public bool IsModelAvailable(PerformanceTier tier) => File.Exists(GetModelPath(tier));

    public IDenoiser CreateDenoiser(PerformanceTier tier, int? numThreads = null, bool calibrateDelay = true)
    {
        var descriptor = Models[tier];
        var path = Path.Combine(_modelsDirectory, descriptor.FileName);
        return new SherpaOnlineDenoiser(
            path,
            tier,
            descriptor.IsGtcrn,
            numThreads ?? descriptor.OptimalNumThreads,
            calibrateDelay,
            knownDelaySamples: descriptor.VerifiedDelaySamples);
    }

    private static string ResolveDefaultModelsDirectory()
    {
        var baseDir = AppContext.BaseDirectory;
        var local = Path.Combine(baseDir, "models");
        if (Directory.Exists(local))
        {
            return local;
        }

        // Walk upward during Visual Studio / dotnet run dev launches
        var dir = new DirectoryInfo(baseDir);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "models");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return local;
    }
}
