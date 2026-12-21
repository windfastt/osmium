using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>
/// A card: Card fill, a 1-DIP Line border, radius 10, padding 16; an optional heading row (<see cref="HeaderedContentControl.Header"/>
/// in CardHeading, and <see cref="HeaderContent"/> right-aligned beside it). The content is clipped to the rounded
/// corners, so nothing paints over them.
/// </summary>
public class Card : HeaderedContentControl
{
    public static readonly StyledProperty<object?> HeaderContentProperty = AvaloniaProperty.Register<Card, object?>(nameof(HeaderContent));

    /// <summary>Content at the right end of the heading row (a button, a tag).</summary>
    public object? HeaderContent { get => GetValue(HeaderContentProperty); set => SetValue(HeaderContentProperty, value); }

    public Card()
    {
        Template = new FuncControlTemplate<Card>((card, scope) =>
        {
            var header = new ContentPresenter { Name = "PART_HeaderPresenter", VerticalAlignment = VerticalAlignment.Center };
            header.Bind(ContentPresenter.ContentProperty, card.GetObservable(HeaderProperty));
            header.Bind(ContentPresenter.ContentTemplateProperty, card.GetObservable(HeaderTemplateProperty));
            var extra = new ContentPresenter { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            extra.Bind(ContentPresenter.ContentProperty, card.GetObservable(HeaderContentProperty));
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Children = { extra, header } };
            DockPanel.SetDock(extra, Dock.Right);
            row.IsVisible = card.Header is not null;
            card.PropertyChanged += (_, e) => { if (e.Property == HeaderProperty) row.IsVisible = card.Header is not null; };
            var content = new ContentPresenter { Name = "PART_ContentPresenter" };
            content.Bind(ContentPresenter.ContentProperty, card.GetObservable(ContentProperty));
            header.RegisterInNameScope(scope);
            content.RegisterInNameScope(scope);
            var border = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16),
                ClipToBounds = true,
                Child = new DockPanel { Children = { row, content } },
            };
            DockPanel.SetDock(row, Dock.Top);
            border.Bind(Border.BackgroundProperty, card.GetResourceObservable(Tokens.Card));
            border.Bind(Border.BorderBrushProperty, card.GetResourceObservable(Tokens.Line));
            border.Bind(Border.BorderThicknessProperty, card.GetResourceObservable(Tokens.BorderWidth));
            return border;
        });
        HeaderTemplate = new FuncDataTemplate<object?>((h, _) => h as Control ?? new TextBlock { Text = h?.ToString(), Classes = { "heading" } });
    }
}
