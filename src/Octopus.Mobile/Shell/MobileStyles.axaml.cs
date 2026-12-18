using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MobileButton = TKCode.Arc.Mobile.Button;

namespace Octopus.Mobile.Shell;

/// <summary>The phone app's shared styles (MobileStyles.axaml).</summary>
public partial class MobileStyles : Styles
{
    static MobileStyles()
    {
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<MobileButton>(OnMobileButtonTemplateApplied);
        ContentControl.ContentProperty.Changed.AddClassHandler<MobileButton>(OnMobileButtonContentOrAlignmentChanged);
        ContentControl.HorizontalContentAlignmentProperty.Changed.AddClassHandler<MobileButton>(OnMobileButtonContentOrAlignmentChanged);
        Visual.BoundsProperty.Changed.AddClassHandler<MobileButton>(OnMobileButtonBoundsChanged);
    }

    public MobileStyles() => AvaloniaXamlLoader.Load(this);

    private static void OnMobileButtonTemplateApplied(MobileButton button, TemplateAppliedEventArgs e)
    {
        var presenter = e.NameScope.Find<ContentPresenter>("PART_ContentPresenter")
            ?? FindButtonContentPresenter(button);
        if (presenter is not null)
        {
            SyncMobileButtonContentPresenter(button, presenter);
        }
    }

    private static void OnMobileButtonContentOrAlignmentChanged(MobileButton button, AvaloniaPropertyChangedEventArgs _)
    {
        if (FindButtonContentPresenter(button) is { } presenter)
        {
            SyncMobileButtonContentPresenter(button, presenter);
        }
    }

    private static void OnMobileButtonBoundsChanged(MobileButton button, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.OldValue is not Rect oldBounds || e.NewValue is not Rect newBounds || newBounds.Width <= oldBounds.Width + 0.5)
        {
            return;
        }

        // On Android, an initial 0-width layout pass clamps TouchTarget(44) - Padding(32) = 12dp on the button's
        // ContentPresenter; when the button subsequently arranges wider, force a fresh measure if the presenter's
        // desired size is still narrower than the newly available inner width.
        if (FindButtonContentPresenter(button) is { } presenter)
        {
            SyncMobileButtonContentPresenter(button, presenter);
            var innerWidth = Math.Max(0, newBounds.Width - button.Padding.Left - button.Padding.Right);
            if (innerWidth > presenter.DesiredSize.Width + 0.5)
            {
                presenter.InvalidateMeasure();
            }
        }
    }

    private static ContentPresenter? FindButtonContentPresenter(MobileButton button)
    {
        if (button.GetVisualChildren().FirstOrDefault() is Border { Child: ContentPresenter direct })
        {
            return direct;
        }
        return button.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault();
    }

    private static void SyncMobileButtonContentPresenter(MobileButton button, ContentPresenter presenter)
    {
        if (button.Content is Control)
        {
            presenter.SetCurrentValue(Layoutable.HorizontalAlignmentProperty, button.HorizontalContentAlignment);
            presenter.SetCurrentValue(ContentPresenter.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch);
            return;
        }

        // Stretch string/text presenters to the full inner width of the button and align via TextAlignment so a
        // stale narrow DesiredSize (e.g. 12dp from a 0-width initial pass on Android) can never clip the label.
        presenter.SetCurrentValue(Layoutable.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        presenter.SetCurrentValue(ContentPresenter.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch);
        presenter.SetCurrentValue(ContentPresenter.TextAlignmentProperty, button.HorizontalContentAlignment switch
        {
            HorizontalAlignment.Left => TextAlignment.Left,
            HorizontalAlignment.Right => TextAlignment.Right,
            _ => TextAlignment.Center,
        });
        presenter.SetCurrentValue(ContentPresenter.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
    }
}
