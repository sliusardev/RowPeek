using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace RowPeek;

/// A thin frame around the statement that Ctrl+Enter would run: it follows the caret and hides while text is selected
/// (then the selection runs) or when the caret is not on a statement.
internal sealed class StatementFrame : IBackgroundRenderer
{
    // Past this size the statement is not looked up on every caret move; Ctrl+Enter still finds it.
    private const int Limit = 2_000_000;
    private readonly TextEditor editor;
    private readonly Engine engine;
    private bool queued;

    public StatementRange? Range { get; private set; }
    public KnownLayer Layer => KnownLayer.Background;

    public StatementFrame(TextEditor editor, Engine engine)
    {
        this.editor = editor;
        this.engine = engine;
        editor.TextArea.TextView.BackgroundRenderers.Add(this);
        editor.TextArea.Caret.PositionChanged += (_, _) => Queue();
        editor.TextArea.SelectionChanged += (_, _) => Queue();
        // The old offsets mean nothing after an edit: drop the frame at once, find it again when the edit settles.
        editor.TextChanged += (_, _) => { Range = null; Queue(); };
        Queue();
    }

    private void Queue()
    {
        if (queued) return;
        queued = true;
        Dispatcher.UIThread.Post(Update, DispatcherPriority.Background);
    }

    internal void Update()
    {
        queued = false;
        string text = editor.Text;
        var next = editor.SelectionLength > 0 || text.Length > Limit ? null : SqlCaret.StatementAt(text, editor.CaretOffset, engine);
        if (next == Range) return;
        Range = next;
        editor.TextArea.TextView.InvalidateLayer(Layer);
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (Range is not { } range || range.End <= range.Start || range.End > editor.Document.TextLength) return;
        if (!editor.TryFindResource("Editor.StatementFrame", editor.ActualThemeVariant, out var resource) || resource is not IBrush brush) return;
        var segment = new TextSegment { StartOffset = range.Start, Length = range.End - range.Start };
        var rects = BackgroundGeometryBuilder.GetRectsForSegment(textView, segment).ToList();
        if (rects.Count == 0) return;
        // Half-pixel edges keep the 1 px line crisp.
        double left = Math.Max(0, Math.Floor(rects.Min(r => r.Left)) - 4) + 0.5;
        double top = Math.Floor(rects.Min(r => r.Top)) - 1.5;
        double right = Math.Min(textView.Bounds.Width - 1, Math.Ceiling(rects.Max(r => r.Right)) + 4) + 0.5;
        double bottom = Math.Ceiling(rects.Max(r => r.Bottom)) + 0.5;
        drawingContext.DrawRectangle(null, new Pen(brush, 1), new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top)));
    }
}
