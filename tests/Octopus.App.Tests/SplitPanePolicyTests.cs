using Octopus.Core.Common;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SplitPanePolicyTests
{
    [Theory]
    [InlineData(0, 1, 4)]
    [InlineData(1, 1, 4)]
    [InlineData(2, 2, 8)]
    [InlineData(3, 3, 12)]
    [InlineData(4, 4, 16)]
    [InlineData(5, 1, 4)]
    [InlineData(-1, 1, 4)]
    public void Screen_count_is_validated_before_computing_the_cap(int screenCount, int effective, int cap)
    {
        Assert.Equal(effective, SplitPanePolicy.EffectiveScreenCount(screenCount));
        Assert.Equal(cap, SplitPanePolicy.MaxPanes(screenCount));
    }

    [Theory]
    [InlineData(0, 1, true)]
    [InlineData(3, 1, true)]
    [InlineData(4, 1, false)]
    [InlineData(5, 1, false)]
    [InlineData(7, 2, true)]
    [InlineData(8, 2, false)]
    public void A_new_group_is_allowed_only_below_the_cap(int existing, int screenCount, bool allowed)
    {
        Assert.Equal(allowed, SplitPanePolicy.CanAddPane(existing, screenCount));
    }
}
