using Microsoft.UI.Content;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using RichEdit.Core;

namespace RichEdit.Maui;

public partial class RichEditorHandler
{
    private InputSystemCursor? _columnCursor;
    private InputSystemCursor? _rowCursor;
    private InputPointerSource? _tablePointerSource;
    private InputCursor? _previousCursor;
    private InputCursor? _tableCursor;
    private Point? _pendingTablePointer;

    private partial bool TryCompleteCompositionCore()
    {
        if (_isComposing)
            return false;
        UpdateCompositionState();
        return !VirtualView.Composition.IsActive;
    }

    private partial void ConnectInputObservation()
    {
        (Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(PlatformView) as SourceTextPeer)?.Connect();
        PlatformView.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(OnTablePointer), true);
        PlatformView.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnTablePointer), true);
        PlatformView.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnTablePointer), true);
        PlatformView.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnTablePointer), true);
        PlatformView.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnTablePointerCanceled), true);
        PlatformView.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnTablePointerCanceled), true);
        PlatformView.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnObservedPointerExited), true);
        PlatformView.Unloaded += OnTableViewUnloaded;
    }

    private partial void DisconnectInputObservation()
    {
        (Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(_adornmentView) as SourceTextPeer)?.Disconnect();
        _adornmentView.RemoveHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(OnTablePointer));
        _adornmentView.RemoveHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnTablePointer));
        _adornmentView.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnTablePointer));
        _adornmentView.RemoveHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnTablePointer));
        _adornmentView.RemoveHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnTablePointerCanceled));
        _adornmentView.RemoveHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnTablePointerCanceled));
        _adornmentView.RemoveHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnObservedPointerExited));
        _adornmentView.Unloaded -= OnTableViewUnloaded;
        ClearTableCursor();
        _columnCursor?.Dispose();
        _rowCursor?.Dispose();
        _columnCursor = _rowCursor = null;
    }

    private partial RichTextCompositionState GetCompositionStateCore() => new(_isComposing, null);

    private partial void ReconcileCompositionSource() => ReadNativeDocumentChange();

    private void OnObservedPointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !args.Pointer.IsInContact)
            ClearTableCursor();
        if (_adornmentsConnected) VirtualView.ObservePointerExit();
    }

    private void OnTablePointerCanceled(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse && _pressedTableBorder.HasValue)
            ClearTableCursor();
    }

    private void OnTableViewUnloaded(object sender, RoutedEventArgs args) => ClearTableCursor();

    private void OnTablePointer(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        if (_structuredNativeMap is not { HasTableCells: true })
        {
            ClearTableCursor();
            return;
        }
        var point = args.GetCurrentPoint(PlatformView);
        var position = new Point(point.Position.X, point.Position.Y);
        if (args.Pointer.IsInContact)
        {
            if (point.Properties.IsLeftButtonPressed)
                DragTableCursor(position, point.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed);
            else ClearTableCursor();
        }
        else QueueTableCursor(position);
    }

    internal void DragTableCursor(Point position, bool pressed)
    {
        _pendingTablePointer = null;
        if (pressed) _pressedTableBorder = HitTestTableBorder(position);
        // Native table resizing owns capture and can move the edge between events.
        // Reassert the original direction after each native mouse update.
        SetTableCursor(_pressedTableBorder ?? TableBorderHit.None);
    }

    internal void QueueTableCursor(Point position)
    {
        _pressedTableBorder = null;
        // The pointer-over visual state sets the island's I-beam after entry.
        // Coalesce movement until WinUI finishes that visual update.
        if (_pendingTablePointer is null && !PlatformView.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateTableCursor)) return;
        _pendingTablePointer = position;
    }

    private void UpdateTableCursor()
    {
        if (_pendingTablePointer is not { } position) return;
        _pendingTablePointer = null;
        SetTableCursor(TableCursorAt(position));
    }

    private void SetTableCursor(TableBorderHit border)
    {
        if (border == TableBorderHit.None)
        {
            RestoreTableCursor();
            return;
        }

        if (_tablePointerSource is null)
        {
            var visual = ElementCompositionPreview.GetElementVisual(PlatformView);
            _tablePointerSource = InputPointerSource.GetForIsland(ContentIsland.GetByVisual(visual));
            _previousCursor = _tablePointerSource.Cursor;
        }
        _tableCursor = border == TableBorderHit.Column
            ? _columnCursor ??= InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast)
            : _rowCursor ??= InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
        _tablePointerSource.Cursor = _tableCursor;
    }

    private void ClearTableCursor()
    {
        _pressedTableBorder = null;
        _pendingTablePointer = null;
        RestoreTableCursor();
    }

    private void RestoreTableCursor()
    {
        if (_tablePointerSource is null) return;
        if (_tablePointerSource.Cursor == _tableCursor) _tablePointerSource.Cursor = _previousCursor;
        _tablePointerSource = null;
        _tableCursor = _previousCursor = null;
    }

    private partial Point TableContentPoint(Point point)
    {
        var origin = TextLayoutOrigin();
        return new(point.X - origin.X, point.Y - origin.Y);
    }

    private partial RichNodeId TableCellAt(StructuredRichNativeMap map, double x, double y)
    {
        if (x < 0 || y < 0) return default;
        NativeGeometryQueryCount++;
        var range = PlatformView.Document.GetRangeFromPoint(new(x, y), PointOptions.ClientCoordinates);
        return map.CellAt(range.StartPosition);
    }

    private bool ObservePointer(PointerRoutedEventArgs args, bool pressed)
    {
        if (!_adornmentsConnected) return false;
        var point = args.GetCurrentPoint(PlatformView);
        var properties = point.Properties;
        var buttons = RichTextPointerButtons.None;
        if (properties.IsLeftButtonPressed)
            buttons |= RichTextPointerButtons.Primary;
        if (properties.IsRightButtonPressed)
            buttons |= RichTextPointerButtons.Secondary;
        if (properties.IsMiddleButtonPressed)
            buttons |= RichTextPointerButtons.Middle;

        var kind = point.PointerDeviceType switch
        {
            PointerDeviceType.Touch => RichTextPointerDeviceKind.Touch,
            PointerDeviceType.Pen => RichTextPointerDeviceKind.Pen,
            _ => RichTextPointerDeviceKind.Mouse,
        };
        return VirtualView.ObservePointer(new(new(point.Position.X, point.Position.Y), kind, buttons, GetEditorModifiers()), pressed);
    }

    private sealed partial class SourceRichEditBox
    {
        protected override void OnPointerCaptureLost(PointerRoutedEventArgs args)
        {
            if (handler._adornmentsConnected)
                handler.VirtualView.ObservePointer(new(Point.Zero, RichTextPointerDeviceKind.Mouse,
                    RichTextPointerButtons.None, EditorKeyModifiers.None), false);
            base.OnPointerCaptureLost(args);
        }

        protected override void OnPointerPressed(PointerRoutedEventArgs args)
        {
            if (handler.ObservePointer(args, true))
            {
                args.Handled = true;
                Focus(FocusState.Pointer);
                CapturePointer(args.Pointer);
            }
            else base.OnPointerPressed(args);
        }
        protected override void OnPointerMoved(PointerRoutedEventArgs args)
        {
            if (handler.ObservePointer(args, false)) args.Handled = true;
            else base.OnPointerMoved(args);
        }
        protected override void OnPointerReleased(PointerRoutedEventArgs args)
        {
            if (handler.ObservePointer(args, false)) { args.Handled = true; ReleasePointerCapture(args.Pointer); }
            else base.OnPointerReleased(args);
        }
    }
}
