using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Files;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verification suite for Phase 2 &amp; Phase 3 mobile ADE closure:
/// intent-first Changes/Diff review loop, Bot mobile calendar, and notification tiers / quiet hours.
/// </summary>
public sealed class MobilePhase2Tests
{
    [Theory]
    [InlineData(".env.production", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("src/App/appsettings.json", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("src/App/Octopus.Mobile.csproj", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("db/migrations/001_init.sql", ChangeImpactCategory.ConfigSensitive)]
    [InlineData(".github/workflows/ci.yml", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("src/Octopus.Mobile/Program.cs", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("tests/Octopus.Mobile.Tests/FilesTests.cs", ChangeImpactCategory.Test)]
    [InlineData("web/src/auth.spec.ts", ChangeImpactCategory.Test)]
    [InlineData("docs/architecture.md", ChangeImpactCategory.DocsStyle)]
    [InlineData("README.md", ChangeImpactCategory.DocsStyle)]
    [InlineData("src/Octopus.Mobile/Hosts/HostsViewModel.cs", ChangeImpactCategory.CoreSource)]
    [InlineData("src/Octopus.Mobile/Shell/MainTabsPage.axaml", ChangeImpactCategory.CoreSource)]
    public void ChangeImpactClassifier_categorizes_core_tests_sensitive_and_docs_accurately(string path, ChangeImpactCategory expected)
    {
        Assert.Equal(expected, ChangeImpactClassifier.Classify(path));
        Assert.Equal(expected == ChangeImpactCategory.ConfigSensitive, ChangeImpactClassifier.IsSensitive(path));
    }

    [AvaloniaFact]
    public async Task ChangesPage_shows_intent_overview_category_filters_and_sends_review_feedback()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var project = phone.Workspace.Hosts[0].Projects[0];
        phone.Shell.ShowChanges(project, workspacePath: null);
        Phone.Settle();

        var page = phone.Top<ChangesPage>();
        var vm = Assert.IsType<ChangesViewModel>(page.DataContext);
        Assert.True(Phone.Until(() => !vm.IsLoading && vm.HasAnyRows));

        Assert.True(vm.ShowIntentSummary);
        Assert.True(vm.ShowReviewActionBar);
        Assert.True(page.FindControl<Control>("ChangesIntentPanel")!.IsVisible);
        Assert.True(page.FindControl<Control>("ChangesReviewActionBar")!.IsVisible);

        var totalBefore = vm.Rows.Count;
        // Filter by CoreSource or Test if present, then back to All.
        if (vm.HasCoreRows)
        {
            vm.SelectCategoryCommand.Execute("1");
            Assert.All(vm.Rows, r => Assert.Equal(ChangeImpactCategory.CoreSource, r.ImpactCategory));
        }
        vm.SelectCategoryCommand.Execute("0");
        Assert.Equal(totalBefore, vm.Rows.Count);

        // Open feedback sheet and send feedback to agent session.
        vm.OpenFeedbackCommand.Execute(null);
        Assert.True(vm.IsFeedbackOpen);
        vm.FeedbackText = "Please split this helper cleanly.";
        Assert.True(vm.CanSendFeedback);
        await vm.SendFeedbackCommand.ExecuteAsync(null);
        Phone.Settle();

        Assert.False(vm.IsFeedbackOpen);
        Assert.NotSame(page, phone.Shell.Top);
    }

    [AvaloniaFact]
    public async Task DiffPage_line_selection_surfaces_contextual_feedback_bar_and_sends_line_comment()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var project = phone.Workspace.Hosts[0].Projects[0];
        var changes = await phone.Workspace.GetChangesAsync(project, workspacePath: null);
        var firstFile = changes.Changes.First(c => !c.IsDirectory);

        phone.Shell.ShowDiff(project, workspacePath: null, firstFile);
        Phone.Settle();

        var page = phone.Top<DiffPage>();
        var vm = Assert.IsType<DiffViewModel>(page.DataContext);
        Assert.True(Phone.Until(() => !vm.IsLoading && vm.Lines.Count > 0));

        // Hunk line is not commentable; added/context line is commentable.
        var hunkLine = vm.Lines.FirstOrDefault(l => l.IsHunk);
        if (hunkLine is not null)
        {
            vm.SelectedLine = hunkLine;
            Assert.False(vm.HasSelectedCommentableLine);
        }

        var codeLine = vm.Lines.First(l => !l.IsHunk && !l.IsNote);
        vm.SelectedLine = codeLine;
        Phone.Pump();

        Assert.True(vm.HasSelectedCommentableLine);
        Assert.True(page.FindControl<Control>("DiffLineFeedbackBar")!.IsVisible);
        Assert.Contains(firstFile.Path, vm.SelectedLineContext);

        vm.OpenLineFeedbackCommand.Execute(null);
        Assert.True(vm.IsLineFeedbackOpen);
        vm.LineFeedbackText = "Add null guard here.";
        await vm.SendLineFeedbackCommand.ExecuteAsync(null);
        Phone.Settle();

        Assert.False(vm.IsLineFeedbackOpen);
        Assert.NotSame(page, phone.Shell.Top);
    }
}
