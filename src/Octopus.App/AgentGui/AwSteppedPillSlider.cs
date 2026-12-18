using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.AgentGui;

/// <summary>
/// Pure AwAUI stepped pill slider mirroring <c>Octopus.App.Common.SteppedPillSlider</c>:
/// discrete tick dots, accent fill groove, elevated thumb, clickable step labels,
/// Left/Right keyboard support, <see cref="SleekStyle"/>, and max-step afterburner accent highlight.
/// </summary>
public sealed class AwSteppedPillSlider : Component
{
    public IReadOnlyList<string> Labels { get; set; } = [];

    public int SelectedIndex { get; set; }

    public bool ShowLabels { get; set; } = true;

    public bool EnableMaxAfterburner { get; set; } = true;

    public bool SleekStyle { get; set; }

    public bool Disabled { get; set; }

    public Action<int>? SelectedIndexChanged { get; set; }

    public int StepCount => Labels.Count;

    public int ClampedIndex => StepCount <= 1 ? 0 : Math.Clamp(SelectedIndex, 0, StepCount - 1);

    public bool IsAtMaxStep => StepCount > 1 && ClampedIndex == StepCount - 1;

    protected override void OnMount()
    {
        AwAgentGuiStyles.EnsureRegistered();
    }

    public void SelectStep(int index)
    {
        if (Disabled || StepCount == 0)
        {
            return;
        }

        var next = Math.Clamp(index, 0, StepCount - 1);
        if (next == SelectedIndex)
        {
            return;
        }

        SelectedIndex = next;
        SelectedIndexChanged?.Invoke(next);
        Invalidate();
    }

    protected override Node Build()
    {
        var count = StepCount;
        var active = ClampedIndex;
        var afterburner = EnableMaxAfterburner && !Disabled && IsAtMaxStep;
        var fillPct = count <= 1 ? 0 : (int)Math.Round(active * 100.0 / (count - 1));

        var trackChildren = new NodeList(count + 1);
        var fillStyle = afterburner
            ? $"position:absolute;left:0;top:0;bottom:0;width:{fillPct}%;border-radius:999px;background:linear-gradient(90deg, var(--arc-accent), var(--octopus-brand-accent, var(--arc-accent-strong)));"
            : $"position:absolute;left:0;top:0;bottom:0;width:{fillPct}%;border-radius:999px;background:linear-gradient(90deg, var(--arc-accent-subtle), var(--arc-accent));";
        trackChildren.Add(new Div { Style = fillStyle });

        for (var i = 0; i < count; i++)
        {
            var stepIndex = i;
            var isActive = stepIndex == active;
            var isPassed = stepIndex < active;
            var dotClass = isActive
                ? (afterburner ? "aw-stepped-slider-dot active max-afterburner" : "aw-stepped-slider-dot active")
                : "aw-stepped-slider-dot";

            var innerDotColor = isPassed
                ? "var(--arc-accent-strong)"
                : "var(--arc-border-strong)";

            var dot = new Div
            {
                Key = $"dot-{stepIndex}",
                Class = dotClass,
                OnClick = _ => SelectStep(stepIndex),
                Children = isActive
                    ? []
                    :
                    [
                        new Div
                        {
                            Style = $"width:5px;height:5px;border-radius:999px;background-color:{innerDotColor};",
                        },
                    ],
            };
            dot.Attributes["data-slot"] = "stepped-slider-stop";
            dot.Attributes["data-step-index"] = stepIndex.ToString();
            dot.Attributes["data-active"] = isActive ? "true" : "false";
            trackChildren.Add(dot);
        }

        var trackClass = afterburner
            ? (SleekStyle ? "aw-stepped-slider-track sleek max-afterburner" : "aw-stepped-slider-track max-afterburner")
            : (SleekStyle ? "aw-stepped-slider-track sleek" : "aw-stepped-slider-track");

        var track = new Div
        {
            Class = trackClass,
            TabIndex = Disabled ? null : 0,
            OnKeyDown = HandleKeyDown,
            Children = trackChildren,
        };
        track.Attributes["data-slot"] = "stepped-slider-track";
        track.Attributes["data-afterburner"] = afterburner ? "true" : "false";
        track.Attributes["data-sleek"] = SleekStyle ? "true" : "false";

        var rootChildren = new NodeList(ShowLabels && count > 0 ? 2 : 1) { track };

        if (ShowLabels && count > 0)
        {
            var labelNodes = new NodeList(count);
            for (var i = 0; i < count; i++)
            {
                var stepIndex = i;
                var isActive = stepIndex == active;
                var color = isActive
                    ? (afterburner ? "var(--octopus-brand-accent)" : "var(--arc-accent-strong)")
                    : "var(--arc-text-muted)";
                var weight = isActive ? "600" : "400";

                var label = new Div
                {
                    Key = $"lbl-{stepIndex}",
                    Style = $"font-size:10.5px;font-weight:{weight};color:{color};cursor:pointer;",
                    OnClick = _ => SelectStep(stepIndex),
                    Children = [new Text(Labels[stepIndex])],
                };
                label.Attributes["data-slot"] = "stepped-slider-label";
                label.Attributes["data-step-index"] = stepIndex.ToString();
                labelNodes.Add(label);
            }

            rootChildren.Add(new Div
            {
                Class = "aw-stepped-slider-labels",
                Children = labelNodes,
            });
        }

        var root = new Div
        {
            Class = "aw-stepped-slider",
            Children = rootChildren,
        };
        root.Attributes["data-slot"] = "stepped-pill-slider";
        root.Attributes["data-selected-index"] = active.ToString();
        return root;
    }

    private void HandleKeyDown(KeyEvent e)
    {
        if (Disabled || StepCount <= 1)
        {
            return;
        }

        if (e.PhysicalKey == PhysicalKey.ArrowLeft || string.Equals(e.Key, "ArrowLeft", StringComparison.Ordinal))
        {
            e.PreventDefault();
            SelectStep(ClampedIndex - 1);
        }
        else if (e.PhysicalKey == PhysicalKey.ArrowRight || string.Equals(e.Key, "ArrowRight", StringComparison.Ordinal))
        {
            e.PreventDefault();
            SelectStep(ClampedIndex + 1);
        }
    }
}
