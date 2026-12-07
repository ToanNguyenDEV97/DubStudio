using DubStudio.Core.Interfaces;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Media;
using DubStudio.Engines.Pipelines;

namespace DubStudio.Engines.Providers;

public static class AiProviderFactory
{
    public static ITtsProvider CreateTtsProvider(AppConfig config)
    {
        return config.TtsProviderType == "LocalHttp"
            ? new LocalHttpTtsProvider(config.LocalTtsEndpoint, config.LocalTtsApiKey)
            : new EdgeNativeTtsProvider();
    }

    public static IContextTranslator CreateTranslator(AppConfig config)
    {
        if (config.TranslatorProviderType == "OpenAiCompatible")
        {
            return new OpenAiCompatibleTranslator(
                config.OpenAiBaseUrl,
                config.OpenAiApiKey,
                config.OpenAiModel,
                config.OpenAiFallbackModels,
                config.SendKeyframesForContext,
                config.MaxRetryCount);
        }

        return new GeminiContextTranslator(
            config.GeminiApiKey,
            config.GeminiModel,
            config.GeminiFallbackModels,
            config.SendKeyframesForContext,
            config.MaxRetryCount);
    }

    public static DubbingPipeline CreatePipeline(AppConfig config, WorkspaceService workspaceService)
    {
        var ffmpeg = new FfmpegService(config.FfmpegPath, config.FfprobePath);
        var transcriber = new WhisperNetTranscriber(workspaceService, config.WhisperModel);
        var translator = CreateTranslator(config);
        var tts = CreateTtsProvider(config);
        var separator = new PassthroughAudioSeparator();

        return new DubbingPipeline(workspaceService, ffmpeg, transcriber, translator, tts, separator, config.TtsConcurrency);
    }
}