using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;

namespace Osmium.Ui.Pages.Parts;

/// <summary>Styles the Settings, Lab, Rules and Cluster pages add to themselves.</summary>
internal static class PageStyles
{
    /// <summary>Scroll bars without their line buttons: a thin bar that never draws arrows outside its track.</summary>
    public static Styles CompactScrollBars() =>
    [
        new Style(x => x.OfType<ScrollBar>().Template().OfType<RepeatButton>().Name("PART_LineUpButton"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, false) },
        },
        new Style(x => x.OfType<ScrollBar>().Template().OfType<RepeatButton>().Name("PART_LineDownButton"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, false) },
        },
        // A check box's words stay in Text when it is checked, hovered or pressed (Fluent's own colours otherwise, which
        // are not the system colours in high contrast).
        new Style(x => x.OfType<CheckBox>().Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Theming.Tokens.Text)) },
        },
        new Style(x => x.OfType<CheckBox>().Class(":checked").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Theming.Tokens.Text)) },
        },
        new Style(x => x.OfType<CheckBox>().Class(":pointerover").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Theming.Tokens.Text)) },
        },
        // A disabled check box's words in the disabled-text colour (Muted; GrayText in high contrast).
        new Style(x => x.OfType<CheckBox>().Class(":disabled").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Theming.Tokens.DisabledText)) },
        },
    ];
}
