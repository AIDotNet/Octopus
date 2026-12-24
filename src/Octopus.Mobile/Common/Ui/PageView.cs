using Octopus.Mobile.Shell;

namespace Octopus.Mobile.Common.Ui;

/// <summary>What the shell tells a page besides that it is gone (<see cref="IClosablePage.OnClosed"/>).</summary>
public interface IMobilePage : IClosablePage
{
    /// <summary>The page above left and this one shows again.</summary>
    void OnRevealed();

    /// <summary>Another page came above this one.</summary>
    void OnCovered();
}

/// <summary>A page of the stack: it owns its view model, from opening until it leaves for good.</summary>
public abstract partial class PageView<TModel> : ModelView<TModel>, IMobilePage where TModel : class
{
    private bool _opened;
    private bool _closed;

    protected override void OnMount()
    {
        base.OnMount();
        if (_opened) return;
        _opened = true;
        OnOpened();
    }

    /// <summary>The page is in the tree for the first time: load, start timers, listen.</summary>
    protected virtual void OnOpened()
    {
    }

    public virtual void OnRevealed()
    {
    }

    public virtual void OnCovered()
    {
    }

    public void OnClosed()
    {
        if (_closed) return;
        _closed = true;
        Close();
        if (HasModel) (Vm as IDisposable)?.Dispose();
    }

    /// <summary>What a page has to let go of itself; its view model is disposed after.</summary>
    protected virtual void Close()
    {
    }
}
