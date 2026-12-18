using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI.Desktop;
using AwAUI.DevTools;
using AwAUI.Media.Desktop;
using AwAUI.UI;
using AwAUI.WebView.Desktop;
using Octopus.App.AwAUI.Composition;

namespace Octopus.App.AwAUI;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var preferGpu = Array.IndexOf(args, "--software") < 0;
        var openDevTools = Array.IndexOf(args, "--devtools") >= 0;
        var initialDark = Array.IndexOf(args, "--dark") >= 0;

        var application = OctopusAwApplication.CreateLive(
            initialDarkOverride: initialDark,
            shutdownMode: ShutdownMode.OnLastWindowClose);

        using var builder = AwAppBuilder.Create()
            .UsePlatformDetect()
            .UseGpuRenderer(preferGpu)
            .UseDefaultTextEngine()
            .ConfigureFonts(fonts => fonts.UseArcFonts())
            .UseMedia()
            .UseWebView()
            .UseAppId("dev.octopus.desktop")
            .ConfigureHost((host, ctx) =>
            {
                host.Root.UseArcFonts();
                if (application.ThemeService is not null)
                {
                    application.ThemeService.Attach(host.Root);
                }
                else
                {
                    ArcTheme.Attach(host.Root);
                }

                var panel = DevToolsPanel.Attach(host, ctx.Platform, ctx.Renderer, ctx.TextEngine);
                if (openDevTools)
                {
                    panel.Open();
                }
            });

        try
        {
            return builder.RunApplication(application, args);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }
}
