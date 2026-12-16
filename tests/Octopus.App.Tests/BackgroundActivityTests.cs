using System.Collections.ObjectModel;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BackgroundActivityTests
{
    [Fact]
    public void LateCauseAndCompletion_PreserveConcurrentTask()
    {
        var rows = new ObservableCollection<BackgroundActivity>();
        BackgroundActivity.Apply(rows, new("a", "Claude", "Working", null, null));
        BackgroundActivity.Apply(rows, new("b", "Monitor", "Logs", null, null));
        BackgroundActivity.Apply(rows, new("a", null, "Wakeup fired", null, null));
        BackgroundActivity.Apply(rows, new("a", null, null, "completed", null));
        Assert.Equal(2, rows.Count);
        Assert.Equal("Wakeup fired", rows[0].Detail);
        Assert.Equal("completed", rows[0].State);
        Assert.Null(rows[1].State);
        BackgroundActivity.Apply(rows, new("b", null, null, "failed", "Disconnected"));
        Assert.Equal("Disconnected", Assert.Single(rows).Detail);
    }
}
