using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common;

namespace Octopus.App.AgentGui;

/// <summary>The glide to the newest message behind the "jump to latest" button.</summary>
public sealed partial class AwAgentTimelineView
{
    private readonly AwScrollEndGlide _jumpGlide = new();

    internal Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    internal UIClock? ClockOverride { get; set; }

    internal bool IsGlidingToBottom => _jumpGlide.IsRunning;

    private void GlideToBottom()
    {
        var clock = ClockOverride ?? Root?.Clock;
        var level = AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride);
        if (clock is null || level != ArcMotionLevel.Full)
        {
            JumpToBottomInstant();
            return;
        }

        _pendingPromptJumpMessageId = null;
        _pinnedToBottom = true;
        _pendingBottomSnap = false;
        _awaitingRemountSnap = false;
        _deferNonTailRowsUntilBottomJump = false;
        _followDeferred = false;
        _userInitiatedScroll = false;
        _hasScrolledInitialHistory = true;
        State.SavedPinnedToBottom = true;
        State.HasSavedScrollPosition = true;
        if (_isScrolledUp)
        {
            _isScrolledUp = false;
            Invalidate();
        }

        if (!_jumpGlide.TryStart(clock, _scrollController, MayJumpGlideMove, () => JumpToBottomInstant()))
        {
            JumpToBottomInstant();
        }
    }

    private bool MayJumpGlideMove()
    {
        if (!IsMounted || !State.IsHostVisible)
        {
            return false;
        }

        if (!IsUserHoldingTimeline())
        {
            return true;
        }

        ReleaseJumpGlideToUser();
        return false;
    }

    private void StopJumpGlide() => _jumpGlide.Stop();

    /// <summary>The user took over mid-glide: stay where the content is now, and follow new output only if that is the end.</summary>
    private void ReleaseJumpGlideToUser()
    {
        StopJumpGlide();
        var offsetY = _scrollController.OffsetY;
        var maxY = _scrollController.MaxOffset.Y;
        _pinnedToBottom = maxY - offsetY <= FollowBottomThreshold;
        _pendingBottomSnap = false;
        _userInitiatedScroll = true;
        _lastObservedOffsetY = offsetY;
        _lastObservedMaxY = maxY;
        State.SavedScrollOffsetY = Math.Max(0.0, offsetY);
        State.SavedPinnedToBottom = _pinnedToBottom;
        State.HasSavedScrollPosition = true;
        if (_isScrolledUp == _pinnedToBottom)
        {
            _isScrolledUp = !_pinnedToBottom;
            Invalidate();
        }
    }
}
