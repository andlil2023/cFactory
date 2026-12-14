using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace CFactory.Dashboard.Components;

// Render a deliberately small, fixed set of elements. Never pass parser-produced HTML
// or attributes to the browser: snapshots come from outside the dashboard.
public sealed class SnapshotMarkdown : ComponentBase
{
    [Parameter] public string Text { get; set; } = "";
    private string? _parsedText;
    private MarkdownDocument? _document;

    protected override void OnParametersSet()
    {
        if (_document is null || _parsedText != Text)
        {
            _parsedText = Text;
            _document = Markdown.Parse(Text ?? "");
        }
    }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", "snapshot");
        if (_document is not null)
            foreach (var block in _document) RenderBlock(builder, block);
        builder.CloseElement();
    }

    private void RenderBlock(RenderTreeBuilder b, Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
                b.OpenElement(0, $"h{heading.Level}");
                RenderInlines(b, heading.Inline);
                b.CloseElement();
                break;
            case ParagraphBlock paragraph:
                b.OpenElement(1, "p");
                RenderInlines(b, paragraph.Inline);
                b.CloseElement();
                break;
            case CodeBlock code:
                b.OpenElement(2, "pre");
                b.OpenElement(3, "code");
                b.AddContent(4, code.Lines.ToString());
                b.CloseElement();
                b.CloseElement();
                break;
            case ListBlock list:
                b.OpenElement(5, list.IsOrdered ? "ol" : "ul");
                if (list.IsOrdered && int.TryParse(list.OrderedStart, out var start) && start >= 0)
                    b.AddAttribute(9, "start", start);
                foreach (var item in list) RenderBlock(b, item);
                b.CloseElement();
                break;
            case QuoteBlock quote:
                b.OpenElement(10, "blockquote");
                foreach (var child in quote) RenderBlock(b, child);
                b.CloseElement();
                break;
            case ListItemBlock item:
                b.OpenElement(6, "li");
                foreach (var child in item) RenderBlock(b, child);
                b.CloseElement();
                break;
            default:
                // Preserve unsupported syntax, including raw HTML, as encoded text.
                b.OpenElement(7, "div");
                b.AddContent(8, Source(block));
                b.CloseElement();
                break;
        }
    }

    private void RenderInlines(RenderTreeBuilder b, ContainerInline? container)
    {
        if (container is null) return;
        for (var inline = container.FirstChild; inline is not null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    b.AddContent(0, literal.Content.ToString());
                    break;
                case LineBreakInline lineBreak:
                    if (lineBreak.IsHard)
                    {
                        b.OpenElement(6, "br");
                        b.CloseElement();
                    }
                    else
                        b.AddContent(1, "\n");
                    break;
                case HtmlInline html:
                    // Markdig retains the complete tag here; inline source spans are
                    // not reliably populated unless source tracking is enabled.
                    b.AddContent(5, html.Tag);
                    break;
                case CodeInline code:
                    b.OpenElement(2, "code");
                    b.AddContent(3, code.Content);
                    b.CloseElement();
                    break;
                case EmphasisInline emphasis:
                    b.OpenElement(4, emphasis.DelimiterCount >= 2 ? "strong" : "em");
                    RenderInlines(b, emphasis);
                    b.CloseElement();
                    break;
                case LinkInline link:
                    // Links (including images) remain noninteractive, as before.
                    RenderInlines(b, link);
                    break;
                default:
                    b.AddContent(5, Source(inline));
                    break;
            }
        }
    }

    private string Source(MarkdownObject node)
    {
        var text = _parsedText ?? "";
        var start = Math.Clamp(node.Span.Start, 0, text.Length);
        var end = Math.Clamp(node.Span.End + 1, start, text.Length);
        return text[start..end];
    }
}
