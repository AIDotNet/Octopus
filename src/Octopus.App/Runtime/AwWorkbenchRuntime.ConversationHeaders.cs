using Octopus.App.AgentGui;
using Octopus.App.Services;
using Octopus.Core.Projects;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    /// <summary>Tells a conversation's header which session it is and which layout to follow.</summary>
    private void AttachConversationHeader(AwAgentGuiTabState state, Project project, ProjectItem item)
    {
        state.Header.SessionTitle = item.DisplayTitle;
        state.Header.ProjectName = project.Name;
        state.Header.Layout = LayoutState;
    }

    /// <summary>Follows renames of sessions and projects.</summary>
    private void RefreshConversationHeaders(ProjectChangedEventArgs e)
    {
        switch (e.Kind)
        {
            case ProjectChangeKind.ItemTitle when e.Item is { } item:
                if (FindConversationState(item.Id) is { } renamed)
                {
                    renamed.Header.SessionTitle = item.DisplayTitle;
                }

                break;
            case ProjectChangeKind.Projects when e.Project is { } project:
                foreach (var projectItem in project.Items)
                {
                    if (FindConversationState(projectItem.Id) is { } state)
                    {
                        state.Header.ProjectName = project.Name;
                    }
                }

                break;
        }
    }
}
