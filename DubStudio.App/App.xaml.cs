using System.IO;
using System.Windows;
using FlyleafLib;

namespace DubStudio.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var ffmpegDir = Path.Combine(AppContext.BaseDirectory, "FFmpeg");

        Engine.Start(new EngineConfig
        {
            FFmpegPath = ffmpegDir,
            UIRefresh = true,
            UIRefreshInterval = 30
        });
    }
}