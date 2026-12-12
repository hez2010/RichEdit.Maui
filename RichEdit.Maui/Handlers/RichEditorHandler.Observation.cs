using RichEdit.Core;

namespace RichEdit.Maui;

internal enum TableBorderHit { None, Column, Row }

public partial class RichEditorHandler
{
    internal const double TableBorderTolerance = 3;

#if WINDOWS || IOS || MACCATALYST
    // Null means hover. A press in text retains None as the pointer crosses dividers.
    private TableBorderHit? _pressedTableBorder;

    private TableBorderHit TableCursorAt(Point point) => _pressedTableBorder ?? HitTestTableBorder(point);

    internal TableBorderHit HitTestTableBorder(Point point)
    {
        if (!_adornmentsConnected || _structuredNativeMap is not { HasTableCells: true } map ||
            VirtualView.IsReadOnly || VirtualView.Composition.IsActive) return TableBorderHit.None;

        // Native layout owns the cell edges. Sampling across them also excludes
        // wrapped lines, paragraph breaks and the interiors of merged cells.
        var local = TableContentPoint(point);
        if (TableCellAt(map, local.X - TableBorderTolerance, local.Y) != TableCellAt(map, local.X + TableBorderTolerance, local.Y))
            return TableBorderHit.Column;
        if (TableCellAt(map, local.X, local.Y - TableBorderTolerance) != TableCellAt(map, local.X, local.Y + TableBorderTolerance))
            return TableBorderHit.Row;
        return TableBorderHit.None;
    }

    private partial Point TableContentPoint(Point point);
    private partial RichNodeId TableCellAt(StructuredRichNativeMap map, double x, double y);
#endif

    private int _compositionOperationDepth;
    private bool _reconcilingInputOperation;

    private bool HasTransientInputSelection => _compositionOperationDepth > 0 && !_reconcilingInputOperation;

    internal void CompleteCompositionTracking()
    {
        _inputPresentationSource = null;
        _inputPresentation = null;
        _inputPresentationMap = null;
        CompleteCompositionTrackingCore();
    }

    partial void CompleteCompositionTrackingCore();

    bool IRichEditorHandler.TryCompleteComposition() => TryCompleteCompositionCore();

    private partial bool TryCompleteCompositionCore();

    private void BeginCompositionOperation(bool startsComposition)
    {
        _compositionOperationDepth++;
        if (startsComposition || VirtualView.Composition.IsActive)
        {
            try { VirtualView.SetCompositionState(new(true, null)); }
            catch { _compositionOperationDepth--; throw; }
            PrepareStructuredComposition();
        }
    }

    private void EndCompositionOperation()
    {
        if (--_compositionOperationDepth != 0)
            return;

        _compositionOperationDepth = 1;
        _reconcilingInputOperation = true;
        try
        {
            ReconcileCompositionSource();
        }
        finally
        {
            _compositionOperationDepth = 0;
            _reconcilingInputOperation = false;
        }

        UpdateCompositionState();
    }

    private void UpdateCompositionState()
    {
        if (_applyingDocument || _compositionOperationDepth != 0)
            return;

        var state = GetCompositionStateCore();
        if (state.Range is { } nativeRange)
        {
            var start = NativeProjection.ToSource(nativeRange.Start);
            state = new(state.IsActive, new(start, NativeProjection.ToSource(nativeRange.End) - start));
        }
        if (state.Range is { } range && range.End > VirtualView.InputSnapshot.Length)
            state = new(state.IsActive, null);

        VirtualView.SetCompositionState(state);
        if (state.IsActive) PrepareStructuredComposition();
        if (!state.IsActive)
            QueueAdornmentLayout();
    }

    private partial RichTextCompositionState GetCompositionStateCore();

    private partial void ReconcileCompositionSource();

    private partial void ConnectInputObservation();

    private partial void DisconnectInputObservation();
}
