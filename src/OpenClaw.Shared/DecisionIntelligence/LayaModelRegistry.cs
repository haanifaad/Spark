using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

namespace OpenClaw.Shared.DecisionIntelligence;

/// <summary>
/// Official registry of verified Laya models, download metadata, checksums, and local file layout.
/// </summary>
public sealed class LayaModelRegistry
{
    private static readonly ImmutableArray<LayaModelDescriptor> VerifiedModels = ImmutableArray.Create(
        new LayaModelDescriptor(
            ModelId: "laya-english",
            DisplayName: "Laya English (ModernBERT-large)",
            CheckpointVariant: "english",
            BaseArchitecture: "ModernBERT-large (421M)",
            ContextWindowTokens: 512,
            DownloadSizeBytes: 840_000_000L, // ~840 MB
            ExtractedSizeBytes: 1_680_000_000L,
            MinimumRamBytes: 2_147_483_648L, // 2 GB
            Sha256Checksum: "PENDING_UPSTREAM_RELEASE_VERIFICATION",
            HuggingFaceRepo: "convaiinnovations/laya",
            Description: "High-speed reflex classification engine optimized for English text triage and safety evaluations.",
            IsRecommended: true
        ),
        new LayaModelDescriptor(
            ModelId: "laya-multilingual",
            DisplayName: "Laya Multilingual (mmBERT-base)",
            CheckpointVariant: "multilingual",
            BaseArchitecture: "mmBERT-base (322M)",
            ContextWindowTokens: 1024,
            DownloadSizeBytes: 650_000_000L, // ~650 MB
            ExtractedSizeBytes: 1_300_000_000L,
            MinimumRamBytes: 1_610_612_736L, // 1.5 GB
            Sha256Checksum: "PENDING_UPSTREAM_RELEASE_VERIFICATION",
            HuggingFaceRepo: "convaiinnovations/laya-multilingual",
            Description: "Zero-shot non-autoregressive decision engine supporting 100+ languages including Malayalam, Hindi, Spanish, and French.",
            IsRecommended: false
        ),
        new LayaModelDescriptor(
            ModelId: "laya-typed-decisions",
            DisplayName: "Laya Typed Decisions (Specialist)",
            CheckpointVariant: "typed-decisions",
            BaseArchitecture: "ModernBERT-large (421M)",
            ContextWindowTokens: 1024,
            DownloadSizeBytes: 855_000_000L, // ~855 MB
            ExtractedSizeBytes: 1_710_000_000L,
            MinimumRamBytes: 2_147_483_648L, // 2 GB
            Sha256Checksum: "PENDING_UPSTREAM_RELEASE_VERIFICATION",
            HuggingFaceRepo: "convaiinnovations/laya-typed-decisions",
            Description: "Fine-tuned checkpoint specifically optimized for complex tool gating, workflow orchestration, and safety guardrails.",
            IsRecommended: false
        )
    );

    public static ImmutableArray<LayaModelDescriptor> GetAllModels() => VerifiedModels;

    public static LayaModelDescriptor? GetModel(string modelId) =>
        VerifiedModels.FirstOrDefault(m => string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase));

    public static LayaModelDescriptor GetRecommendedModel() =>
        VerifiedModels.FirstOrDefault(m => m.IsRecommended) ?? VerifiedModels[0];

    /// <summary>
    /// Checks if a specified model is downloaded and contains genuine ONNX model weights on disk (excluding placeholders).
    /// </summary>
    public static bool IsModelDownloaded(string modelsDirectory, string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelsDirectory) || !Directory.Exists(modelsDirectory))
            return false;

        var modelDir = Path.Combine(modelsDirectory, modelId);
        if (!Directory.Exists(modelDir))
            return false;

        var onnxFile = Path.Combine(modelDir, "model.onnx");
        if (!File.Exists(onnxFile))
            return false;

        try
        {
            var fileInfo = new FileInfo(onnxFile);
            // Real neural weights for ModernBERT / mmBERT are 500MB+. Exclude small placeholder text files.
            return fileInfo.Length > 1024 * 1024;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Calculates disk space occupied by a model on disk.
    /// </summary>
    public static long GetModelDiskUsageBytes(string modelsDirectory, string modelId)
    {
        var modelDir = Path.Combine(modelsDirectory, modelId);
        if (!Directory.Exists(modelDir))
            return 0;

        try
        {
            var dirInfo = new DirectoryInfo(modelDir);
            return dirInfo.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch
        {
            return 0;
        }
    }
}
