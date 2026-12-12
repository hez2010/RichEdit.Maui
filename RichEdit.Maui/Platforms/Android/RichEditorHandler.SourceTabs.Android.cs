using Android.Text;
using Android.Text.Style;

namespace RichEdit.Maui;

public partial class RichEditorHandler
{
    private void RefreshSourceTabStops(ISpannable text, RichTextDocumentSnapshot snapshot, TextSpan range)
    {
        if (VirtualView.SourceSession is null || snapshot.Length == 0) return;
        var buffer = snapshot.TextBuffer;
        var first = buffer.GetLine(buffer.GetPosition(range.Start).Line).Span.Start;
        var lastLine = buffer.GetLine(buffer.GetPosition(range.End).Line);
        var last = lastLine.Span.End + lastLine.LineBreakLength;
        // The common tab-free source needs no paragraph descriptors or JNI
        // substring calls. Clear existing stops once, then inspect bounded text.
        RemoveIntersectingParagraphSpans<TabStopSpanStandard>(text, first, last);
        var position = first;
        var scannedUntil = first;
        foreach (var chunk in buffer.GetChunks(new(first, last - first)))
        {
            var span = chunk.Span;
            var offset = Math.Max(0, scannedUntil - position);
            while (offset < span.Length && span[offset..].IndexOf('\t') is var tab && tab >= 0)
            {
                var line = buffer.GetLine(buffer.GetPosition(position + offset + tab).Line);
                scannedUntil = line.Span.End + line.LineBreakLength;
                ApplySourceTabStops(text, line.Span.Start, scannedUntil, buffer.GetText(line.Span));
                offset = scannedUntil - position;
            }
            position += span.Length;
        }
    }

    private void ApplySourceTabStops(ISpannable text, int start, int end, string value)
    {
        // MeasureText rounds each measurement up to a pixel. GetRunAdvance
        // preserves fractional glyph metrics, including linear/subpixel text.
        var advance = PlatformView.Paint!.GetRunAdvance(" ", 0, 1, 0, 1, false, 1);
        // TabStopSpan accepts whole pixels. Round the interval down once and
        // keep all stops on that grid, so text after an earlier tab cannot end
        // just short of a stop because successive stops were rounded differently.
        var interval = Math.Max(1, Math.Floor(advance * VirtualView.SourceTabSize));
        if (VirtualView.SourceWordWrap)
        {
            // A wrapped visual line restarts its tab grid at the leading edge.
            // Only stops within the native viewport can affect wrapped text.
            var width = PlatformView.Width > 0 ? PlatformView.Width - PlatformView.CompoundPaddingLeft - PlatformView.CompoundPaddingRight :
                PlatformView.Resources!.DisplayMetrics!.WidthPixels;
            for (var stop = 1; stop * interval <= Math.Max(1, width) + interval; stop++) AddStop(stop * interval);
            return;
        }
        var segment = 0;
        double stopPosition = 0;
        for (var offset = value.IndexOf('\t'); offset >= 0; offset = value.IndexOf('\t', segment))
        {
            // Each tab ends a shaping run and places the pen on an integral grid stop.
            var advanceToTab = offset == segment ? 0 :
                Android.Text.Layout.GetDesiredWidth(text, start + segment, start + offset, PlatformView.Paint!);
            stopPosition += (Math.Floor((advanceToTab + 0.001) / interval) + 1) * interval;
            AddStop(stopPosition);
            segment = offset + 1;
        }
        void AddStop(double pixels) => text.SetSpan(new TabStopSpanStandard(checked((int)pixels)), start, end, SpanTypes.Paragraph);
    }
}
