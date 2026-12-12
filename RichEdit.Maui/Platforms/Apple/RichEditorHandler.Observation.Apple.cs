#if IOS || MACCATALYST
using CoreGraphics;
using Foundation;
using RichEdit.Core;
using UIKit;

namespace RichEdit.Maui
{
    public partial class RichEditorHandler
    {
        private partial bool TryCompleteCompositionCore()
        {
            PlatformView.UnmarkText();
            return !VirtualView.Composition.IsActive;
        }

        private UIHoverGestureRecognizer? _pointerHover;
        private UIPointerInteraction? _tablePointer;
        private TablePointerDelegate? _tablePointerDelegate;

        private partial void ConnectInputObservation()
        {
            PlatformView.ProjectionHandler = this;
            _sourceDragDelegate = new(this);
            PlatformView.TextDragDelegate = _sourceDragDelegate;
            PlatformView.CompositionStarting = BeginCompositionOperation;
            PlatformView.CompositionCompleted = EndCompositionOperation;
            PlatformView.PointerObserved = (args, pressed) =>
            {
                return VirtualView.ObservePointer(args, pressed);
            };
            _pointerHover = new UIHoverGestureRecognizer(recognizer =>
            {
                if (recognizer.State is UIGestureRecognizerState.Ended or UIGestureRecognizerState.Cancelled)
                {
                    VirtualView.ObservePointerExit();
                    return;
                }

                var point = recognizer.LocationInView(PlatformView);
                VirtualView.ObservePointer(new(new(point.X - PlatformView.ContentOffset.X, point.Y - PlatformView.ContentOffset.Y),
                    RichTextPointerDeviceKind.Mouse, RichTextPointerButtons.None, EditorKeyModifiers.None), false);
            })
            { CancelsTouchesInView = false, DelaysTouchesBegan = false, DelaysTouchesEnded = false };
            PlatformView.AddGestureRecognizer(_pointerHover);
            _tablePointerDelegate = new(this);
            _tablePointer = new(_tablePointerDelegate);
            PlatformView.AddInteraction(_tablePointer);
        }

        private partial void DisconnectInputObservation()
        {
            _adornmentView.ProjectionHandler = null;
            _adornmentView.TextDragDelegate = null;
            _sourceDragDelegate?.Dispose();
            _sourceDragDelegate = null;
            _adornmentView.CompositionStarting = null;
            _adornmentView.CompositionCompleted = null;
            _adornmentView.PointerObserved = null;
            _pressedTableBorder = null;
            if (_tablePointer is not null)
            {
                _adornmentView.RemoveInteraction(_tablePointer);
                _tablePointer.Dispose();
                _tablePointer = null;
                _tablePointerDelegate!.Dispose();
                _tablePointerDelegate = null;
            }
            if (_pointerHover is null)
                return;

            _adornmentView.RemoveGestureRecognizer(_pointerHover);
            _pointerHover.Dispose();
            _pointerHover = null;
        }

        internal void ObserveTablePointer(CGPoint location, UITouchPhase phase, RichTextPointerButtons buttons)
        {
            if (phase == UITouchPhase.Began && (buttons & RichTextPointerButtons.Primary) != 0 &&
                _structuredNativeMap is { HasTableCells: true })
                _pressedTableBorder = HitTestTableBorder(new(location.X, location.Y));
            else if (phase is UITouchPhase.Ended or UITouchPhase.Cancelled && _pressedTableBorder.HasValue)
                _pressedTableBorder = null;
            else return;

            _tablePointer?.Invalidate();
        }

        private partial Point TableContentPoint(Point point)
        {
            var inset = PlatformView.TextContainerInset;
            return new(point.X - inset.Left, point.Y - inset.Top);
        }

        private partial RichNodeId TableCellAt(StructuredRichNativeMap map, double x, double y)
        {
            var layout = PlatformView.LayoutManager;
            var point = new CGPoint(x, y);
            var glyph = layout.GetGlyphIndex(point, PlatformView.TextContainer);
            if (glyph >= layout.NumberOfGlyphs || !layout.GetLineFragmentRect(glyph).Contains(point)) return default;
            return map.CellAt(checked((int)layout.GetCharacterIndex(glyph)));
        }

        private sealed class TablePointerDelegate(RichEditorHandler handler) : UIPointerInteractionDelegate
        {
            public override UIPointerRegion? GetRegionForRequest(UIPointerInteraction interaction, UIPointerRegionRequest request,
                UIPointerRegion defaultRegion)
            {
                var point = request.Location;
                var hit = handler.TableCursorAt(new(point.X, point.Y));
                if (hit == TableBorderHit.None) return null;
                using var identifier = NSNumber.FromInt32((int)hit);
                var region = handler._pressedTableBorder.HasValue ? defaultRegion.Rect : new CGRect(point.X - 1, point.Y - 1, 2, 2);
                return UIPointerRegion.Create(region, identifier);
            }

            public override UIPointerStyle? GetStyleForRegion(UIPointerInteraction interaction, UIPointerRegion region)
            {
                if (region.Identifier is not NSNumber identifier) return null;
                var column = identifier.Int32Value == (int)TableBorderHit.Column;
                CGPoint Vertex(int x, int y) => column ? new(x, y) : new(y, x);
                using var path = new UIBezierPath();
                path.MoveTo(Vertex(-11, 0));
                path.AddLineTo(Vertex(-5, -6));
                path.AddLineTo(Vertex(-5, -1));
                path.AddLineTo(Vertex(5, -1));
                path.AddLineTo(Vertex(5, -6));
                path.AddLineTo(Vertex(11, 0));
                path.AddLineTo(Vertex(5, 6));
                path.AddLineTo(Vertex(5, 1));
                path.AddLineTo(Vertex(-5, 1));
                path.AddLineTo(Vertex(-5, 6));
                path.ClosePath();
                using var shape = UIPointerShape.Create(path);
                return UIPointerStyle.Create(shape, UIAxis.Neither);
            }
        }

        private partial RichTextCompositionState GetCompositionStateCore()
        {
            using var marked = PlatformView.MarkedTextRange;
            if (marked is null)
                return default;

            var start = checked((int)PlatformView.GetDisplayOffset(PlatformView.BeginningOfDocument, marked.Start));
            var end = checked((int)PlatformView.GetDisplayOffset(PlatformView.BeginningOfDocument, marked.End));
            return new(true, start >= 0 && end >= start ? new(start, end - start) : null);
        }

        private partial void ReconcileCompositionSource()
        {
            if (_nativeEditGeneration != _readNativeGeneration || !NativeTextMatchesDisplay)
                OnNativeDocumentChanged(PlatformView);

            OnNativeSelectionChanged(PlatformView);
        }
    }
}

namespace RichEdit.Maui.Platforms.Apple
{
    public partial class RichTextView
    {
        internal RichEditorHandler? ProjectionHandler { get; set; }
        internal Action<bool>? CompositionStarting { get; set; }
        internal Action? CompositionCompleted { get; set; }
        internal Func<RichTextPointerEventArgs, bool, bool>? PointerObserved { get; set; }

        internal bool MoveSourceVertically(EditorKey key, EditorKeyModifiers modifiers)
        {
            if (ProjectionHandler is not { NativeProjection.IsEmpty: false } handler || key is not (EditorKey.Up or EditorKey.Down) ||
                modifiers is not (EditorKeyModifiers.None or EditorKeyModifiers.Shift))
                return false;

            var selection = handler.VirtualView.SelectionState;
            var position = handler.NativeProjection.ToDisplay(selection).Active;
            var direction = key == EditorKey.Up ? UITextLayoutDirection.Up : UITextLayoutDirection.Down;
            do
            {
                using var current = GetDisplayPosition(BeginningOfDocument, position);
                using var next = current is null ? null : GetDisplayPosition(current, direction, 1);
                if (next is null)
                    return true;

                var offset = (int)GetDisplayOffset(BeginningOfDocument, next);
                if (offset == position)
                    return true;

                position = offset;
            } while (handler.IsDisplayReservationLine(position));

            var source = handler.NativeProjection.ToSource(position);
            handler.VirtualView.SelectionState = new(modifiers == EditorKeyModifiers.Shift ? selection.Anchor : source, source);
            return true;
        }

        /// <inheritdoc />
        public override void SetMarkedText(string markedText, NSRange selectedRange)
        {
            CompositionStarting?.Invoke(true);
            try
            {
                base.SetMarkedText(markedText, selectedRange);
            }
            finally
            {
                CompositionCompleted?.Invoke();
            }
        }

        /// <inheritdoc />
        public override void UnmarkText()
        {
            CompositionStarting?.Invoke(false);
            try
            {
                base.UnmarkText();
            }
            finally
            {
                CompositionCompleted?.Invoke();
            }
        }

        /// <inheritdoc />
        public override void InsertText(string text)
        {
            if (text is "\n" or "\r" or "\r\n" && ProjectionHandler?.VirtualView.TryHandleStructuredListKey(EditorKey.Enter) == true) return;
            CompositionStarting?.Invoke(false);
            // Direct UITextInput insertion can omit ShouldChangeText. Retain its
            // native replacement range for the same validated incremental reader.
            ProjectionHandler?.RecordNativeInsertion();
            try
            {
                base.InsertText(text);
            }
            finally
            {
                CompositionCompleted?.Invoke();
            }
        }

        /// <inheritdoc />
        public override void DeleteBackward()
        {
            if (ProjectionHandler?.VirtualView.TryHandleStructuredListKey(EditorKey.Backspace) == true) return;
            if (ProjectionHandler?.VirtualView.DeleteStructuredSelection() == true) return;
            ProjectionHandler?.PrepareNativeSourceKey(EditorKey.Backspace);
            base.DeleteBackward();
        }

        /// <inheritdoc />
        public override void TouchesBegan(NSSet touches, UIEvent? evt)
        {
            if (ObserveTouches(touches, evt, true)) { BecomeFirstResponder(); return; }
            base.TouchesBegan(touches, evt);
        }

        /// <inheritdoc />
        public override void TouchesMoved(NSSet touches, UIEvent? evt)
        {
            if (ObserveTouches(touches, evt, false)) return;
            base.TouchesMoved(touches, evt);
        }

        private bool ObserveTouches(NSSet touches, UIEvent? evt, bool pressed)
        {
            if (PointerObserved is null)
                return false;

            var handled = false;

            foreach (var touch in touches.Cast<UITouch>())
            {
                var location = touch.LocationInView(this);
                var kind = touch.Type switch
                {
                    UITouchType.Stylus => RichTextPointerDeviceKind.Pen,
                    UITouchType.IndirectPointer => RichTextPointerDeviceKind.Mouse,
                    _ => RichTextPointerDeviceKind.Touch,
                };
                var modifiers = EditorKeyModifiers.None;
                var flags = evt?.ModifierFlags ?? 0;
                if ((flags & UIKeyModifierFlags.Shift) != 0)
                    modifiers |= EditorKeyModifiers.Shift;
                if ((flags & UIKeyModifierFlags.Control) != 0)
                    modifiers |= EditorKeyModifiers.Control;
                if ((flags & UIKeyModifierFlags.Alternate) != 0)
                    modifiers |= EditorKeyModifiers.Alt;
                if ((flags & UIKeyModifierFlags.Command) != 0)
                    modifiers |= EditorKeyModifiers.Meta;

                var buttons = kind == RichTextPointerDeviceKind.Mouse ? RichTextPointerButtons.None : RichTextPointerButtons.Primary;
                if ((evt?.ButtonMask & UIEventButtonMask.Primary) != 0)
                    buttons |= RichTextPointerButtons.Primary;
                if ((evt?.ButtonMask & UIEventButtonMask.Secondary) != 0)
                    buttons |= RichTextPointerButtons.Secondary;

                if (touch.Phase is UITouchPhase.Ended or UITouchPhase.Cancelled) buttons = RichTextPointerButtons.None;
                if (kind == RichTextPointerDeviceKind.Mouse)
                    ProjectionHandler?.ObserveTablePointer(location, touch.Phase, buttons);
                handled |= PointerObserved(new(new(location.X - ContentOffset.X, location.Y - ContentOffset.Y), kind, buttons, modifiers), pressed);
            }
            return handled;
        }

        /// <inheritdoc />
        public override void TouchesEnded(NSSet touches, UIEvent? evt)
        {
            if (!ObserveTouches(touches, evt, false)) base.TouchesEnded(touches, evt);
        }

        /// <inheritdoc />
        public override void TouchesCancelled(NSSet touches, UIEvent? evt)
        {
            if (!ObserveTouches(touches, evt, false)) base.TouchesCancelled(touches, evt);
        }
    }
}
#endif
