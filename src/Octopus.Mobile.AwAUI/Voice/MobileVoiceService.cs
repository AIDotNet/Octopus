using CommunityToolkit.Mvvm.ComponentModel;

namespace Octopus.Mobile.Voice;

public enum VoiceEngineKind
{
    System = 0,
    OctopusCloud = 1,
    OpenAi = 2,
    Aliyun = 3,
    Volcengine = 4,
}

public enum VoiceCaptureState
{
    Idle = 0,
    Listening = 1,
    Processing = 2,
    Cancelled = 3,
    Error = 4,
}

/// <summary>
/// Hold-to-talk mobile voice input controller and engine preferences.
/// Platform heads plug in a native microphone/recognizer callback; headless tests and desktop preview
/// can exercise the full state machine deterministically.
/// </summary>
public sealed partial class MobileVoiceService : ObservableObject
{
    [ObservableProperty] public partial VoiceEngineKind Engine { get; set; } = VoiceEngineKind.System;
    [ObservableProperty] public partial VoiceCaptureState State { get; set; } = VoiceCaptureState.Idle;
    [ObservableProperty] public partial string PartialTranscript { get; set; } = string.Empty;
    [ObservableProperty] public partial string Hotwords { get; set; } = "Octopus, AwAUI, Claude, Codex";
    [ObservableProperty] public partial bool IsAvailable { get; set; } = true;
    [ObservableProperty] public partial string? ErrorMessage { get; set; }

    public Func<CancellationToken, Task<string?>>? NativeRecognizer { get; set; }

    public event Action<string>? TranscriptCommitted;

    public void BeginHoldToTalk()
    {
        if (!IsAvailable)
        {
            State = VoiceCaptureState.Error;
            ErrorMessage = "Microphone unavailable";
            return;
        }
        ErrorMessage = null;
        PartialTranscript = string.Empty;
        State = VoiceCaptureState.Listening;
    }

    public void UpdatePartialTranscript(string text)
    {
        if (State != VoiceCaptureState.Listening) return;
        PartialTranscript = text ?? string.Empty;
    }

    public void CancelHoldToTalk()
    {
        PartialTranscript = string.Empty;
        State = VoiceCaptureState.Cancelled;
        State = VoiceCaptureState.Idle;
    }

    public async Task<string?> FinishHoldToTalkAsync(CancellationToken cancellationToken = default)
    {
        if (State != VoiceCaptureState.Listening) return null;
        State = VoiceCaptureState.Processing;

        var finalText = (string?)PartialTranscript;
        if (NativeRecognizer is not null)
        {
            finalText = await NativeRecognizer(cancellationToken).ConfigureAwait(false);
        }

        State = VoiceCaptureState.Idle;
        PartialTranscript = string.Empty;

        if (!string.IsNullOrWhiteSpace(finalText))
        {
            var trimmed = finalText.Trim();
            TranscriptCommitted?.Invoke(trimmed);
            return trimmed;
        }
        return null;
    }
}
