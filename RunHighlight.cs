using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace RowPeek;

internal sealed class RunHighlight(TextEditor editor) : IBackgroundRenderer
{
    private readonly Stopwatch elapsed = new();
    private DispatcherTimer? timer;
    private TextSegment segment = new();
    public KnownLayer Layer => KnownLayer.Background;

    public void Show(int start, int length)
    {
        Clear();
        if (length == 0) return;
        segment = new TextSegment { StartOffset = start, Length = length };
        var view = editor.TextArea.TextView;
        view.BackgroundRenderers.Add(this);
        elapsed.Restart();
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_, _) =>
        {
            if (elapsed.ElapsedMilliseconds >= 1000) Clear();
            else view.InvalidateLayer(Layer);
        };
        editor.TextChanged += OnEdit;
        timer.Start();
        view.InvalidateLayer(Layer);
    }

    private void OnEdit(object? sender, EventArgs e) => Clear();
    private void Clear()
    {
        if (timer == null) return;
        timer.Stop();
        timer = null;
        editor.TextChanged -= OnEdit;
        editor.TextArea.TextView.BackgroundRenderers.Remove(this);
        editor.TextArea.TextView.InvalidateLayer(Layer);
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!editor.TryFindResource("Editor.RunHighlight", editor.ActualThemeVariant, out var resource) || resource is not IBrush brush) return;
        using var opacity = drawingContext.PushOpacity(Math.Clamp(1 - elapsed.Elapsed.TotalSeconds, 0, 1));
        foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
            drawingContext.FillRectangle(brush, rect);
    }
}
