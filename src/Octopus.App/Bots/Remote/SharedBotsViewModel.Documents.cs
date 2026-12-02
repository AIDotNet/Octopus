namespace Octopus.App.Bots.Remote;

public sealed partial class SharedBotsViewModel
{
    internal event Action? CloseDocumentRequested;
    internal event Action<int>? SelectDocumentRequested;
    internal event Action<int>? CycleDocumentRequested;
    internal event Action? FocusDocumentRequested;

    internal void CloseActiveDocument() => CloseDocumentRequested?.Invoke();
    internal void SelectDocument(int number) => SelectDocumentRequested?.Invoke(number);
    internal void CycleDocument(int delta) => CycleDocumentRequested?.Invoke(delta);
    internal void FocusDocument() => FocusDocumentRequested?.Invoke();
}
