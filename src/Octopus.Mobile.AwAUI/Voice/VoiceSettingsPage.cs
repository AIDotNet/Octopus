using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;

namespace Octopus.Mobile.Voice;

/// <summary>Voice dictation engine selection and hotwords configuration page.</summary>
public sealed class VoiceSettingsPage : Component
{
    public MobileVoiceService? Voice { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var voice = Voice ?? MobileHost.Voice;
        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.VoiceSettingsTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.VoiceSettingsTitle),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new RadioCards
                        {
                            Value = voice.Engine.ToString(),
                            ValueChanged = v =>
                            {
                                if (Enum.TryParse<VoiceEngineKind>(v, out var parsed))
                                {
                                    voice.Engine = parsed;
                                    if (IsMounted) Invalidate();
                                }
                            },
                            Options =
                            [
                                new MobileRadioCardOption(
                                    VoiceEngineKind.System.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineSystem),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineSystemHint)),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.OctopusCloud.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineOctopus),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineOctopusHint)),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.OpenAi.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineOpenAi),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineOpenAiHint)),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.Aliyun.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineAliyun),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineAliyunHint)),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.Volcengine.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineVolcengine),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineVolcengineHint)),
                            ],
                        },
                        new Div
                        {
                            Class = "mob-card",
                            Children =
                            [
                                new TextField
                                {
                                    Label = "Hotwords",
                                    Value = voice.Hotwords,
                                    ValueChanged = v =>
                                    {
                                        voice.Hotwords = v;
                                        if (IsMounted) Invalidate();
                                    },
                                    Clearable = true,
                                },
                            ],
                        },
                    ],
                },
            ],
        };
    }
}
