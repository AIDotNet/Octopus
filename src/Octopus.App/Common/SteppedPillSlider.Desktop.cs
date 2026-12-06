using Octopus.App.Plugins;

namespace Octopus.App.Common;

public sealed partial class SteppedPillSlider
{
    private bool _subscribedPluginEffects;

    partial void AttachExternalLifecycleTrackers()
    {
        if (_subscribedPluginEffects) return;
        PluginThemes.ActiveEffectsChanged += OnThemeEffectsChanged;
        _subscribedPluginEffects = true;
    }

    partial void DetachExternalLifecycleTrackers()
    {
        if (!_subscribedPluginEffects) return;
        PluginThemes.ActiveEffectsChanged -= OnThemeEffectsChanged;
        _subscribedPluginEffects = false;
    }

    partial void QueryExternalReduceMotion(ref bool reduceMotion)
    {
        if (PluginThemes.IsReduceMotionEnabled)
        {
            reduceMotion = true;
        }
    }

    private void OnThemeEffectsChanged(object? sender, EventArgs e)
    {
        UpdateAfterburnerLifecycle();
        InvalidateVisual();
    }
}
