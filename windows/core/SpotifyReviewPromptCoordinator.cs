namespace SpotifySeek.Native.Core;

/// <summary>Serialises review dialogs and remembers completion prompts that arrive behind an open dialog.</summary>
public sealed class SpotifyReviewPromptCoordinator
{
    private bool _dialogOpen;
    private bool _promptDeferred;

    public bool IsDialogOpen => _dialogOpen;

    public bool TryBeginDialog()
    {
        if (_dialogOpen) return false;
        _dialogOpen = true;
        return true;
    }

    public void DeferPrompt() => _promptDeferred = true;

    public void CompleteDialog() => _dialogOpen = false;

    public bool TryTakeDeferredPrompt()
    {
        if (_dialogOpen || !_promptDeferred) return false;
        _promptDeferred = false;
        return true;
    }
}
