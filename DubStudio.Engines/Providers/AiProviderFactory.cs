using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Media;
using DubStudio.Engines.Pipelines;

namespace DubStudio.Engines.Providers;

public static class AiProviderFactory
{
    public static ITtsProvider CreateTtsProvider(AppConfig config, string? appDataRoot = null)
    {
        var resolvedRoot = !string.IsNullOrWhiteSpace(appDataRoot)
            ? appDataRoot
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DubStudio");

        return config.TtsProviderType switch
        {
            "VieNeuSidecar" => new VieNeuSidecarTtsProvider(
                resolvedRoot,
                config.VieNeuProfile,
                config.VieNeuSidecarPort,
                config.LocalTtsRefAudioPath,
                config.LocalTtsRefText),
            "LocalHttp" => new LocalHttpTtsProvider(config),
            _ => new EdgeNativeTtsProvider()
        };
    }
    public static IContextTranslator CreateTranslator(AppConfig config)
    {
        config.EnsureProviderProfilesInitialized();
        config.SyncActiveProfileToLegacyFields();
        var activeProfile = config.GetActiveTranslatorProfile();
        bool effectiveSendKeyframes = config.SendKeyframesForContext && activeProfile.SupportsVision;

        if (string.Equals(config.TranslatorProviderType, "FreeWeb", StringComparison.OrdinalIgnoreCase))
            return new FreeWebTranslator("vi");

        if (config.TranslatorProviderType == "OpenAiCompatible")
        {
            return new OpenAiCompatibleTranslator(
                config.OpenAiBaseUrl,
                config.OpenAiApiKey,
                config.OpenAiModel,
                config.OpenAiFallbackModels,
                effectiveSendKeyframes,
                config.MaxRetryCount);
        }

        // Nếu chưa nhập Gemini API Key -> tự dự phòng sang Dịch miễn phí để chạy trọn luồng
        if (string.IsNullOrWhiteSpace(config.GeminiApiKey))
            return new FreeWebTranslator("vi");

        return new GeminiContextTranslator(
            config.GeminiApiKey,
            config.GeminiModel,
            config.GeminiFallbackModels,
            effectiveSendKeyframes,
            config.MaxRetryCount);
    }

    public static DubbingPipeline CreatePipeline(AppConfig config, WorkspaceService workspaceService)
    {
        var ffmpeg = new FfmpegService(config.FfmpegPath, config.FfprobePath);
        var transcriber = new WhisperNetTranscriber(workspaceService, config.WhisperModel);
        var translator = CreateTranslator(config);
        var tts = CreateTtsProvider(config, workspaceService.AppDataRoot);
        IAudioSeparator separator =
            config.EnableVocalSeparation && VocalSeparatorModelManager.IsInstalled(workspaceService.ModelsDir)
                ? new OnnxVocalSeparator(workspaceService.ModelsDir, config.FfmpegPath)
                : new PassthroughAudioSeparator();

        int effectiveConcurrency = config.TtsProviderType == "VieNeuSidecar" ? 1 : config.TtsConcurrency;
        return new DubbingPipeline(
            workspaceService,
            ffmpeg,
            transcriber,
            translator,
            tts,
            separator,
            effectiveConcurrency,
            config.AutoExtendSlotForTts)
        {
            GlobalFilmGlossary = config.GlobalFilmGlossary ?? string.Empty,
            GlobalPronunciationDictionary = config.GlobalPronunciationDictionary ?? string.Empty
        };
    }
}