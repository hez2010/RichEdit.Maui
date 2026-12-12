using RichEdit.Core;
using System.Runtime.CompilerServices;
using CoreTextSelection = RichEdit.Core.RichTextSelection;

namespace RichEdit.Maui;

public sealed partial class RichTextDocument
{
    private static readonly ConditionalWeakTable<RichDocument, RichTextDocument> StructuredProjections = new();
    internal RichDocument? StructuredDocument { get; }
    internal RichTextProjection? StructuredProjection { get; private set; }
    internal RichTextViewScope? StructuredScope { get; }
    internal RichNodeId? StructuredRoot => StructuredScope?.Root;
    internal RichTextProjection? ProjectStructuredSnapshot(RichDocumentSnapshot snapshot) => StructuredScope is null ? snapshot.ProjectText() : StructuredScope.Project(snapshot);
    private readonly IDisposable? _structuredSubscription;
    private object? _structuredOrigin;
    private RichTextChangeSet? _lastStructuredChange;
    private RichTextChangeSet? _structuredCorrections;

    private string SerializeStructured()
    {
        using var stream = new MemoryStream();
        RichEdit.Core.Rtf.RtfCodec.WriteAsync(StructuredDocument!.CurrentSnapshot, stream).GetAwaiter().GetResult();
        return System.Text.Encoding.ASCII.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
    }

    internal static RichTextDocument ProjectStructured(RichDocument document) => StructuredProjections.GetValue(document, static model => new(model));
    internal static RichTextDocument ProjectStructured(RichDocument document, RichTextViewScope? scope) => scope is null
        ? ProjectStructured(document) : new(document, scope);

    private RichTextDocument(RichDocument document, RichTextViewScope? scope = null)
    {
        StructuredDocument = document;
        StructuredScope = scope;
        StructuredProjection = ProjectStructuredSnapshot(document.CurrentSnapshot) ?? throw new ArgumentException("The native text scope does not exist.", nameof(scope));
        _snapshot = RichTextDocumentSnapshot.CreateStructuredProjection(StructuredProjection);
        Tracking = new(() => Length, document.VerifyAccess);
        _structuredSubscription = document.SubscribeProjection(PublishStructured);
        var owner = new WeakReference<RichTextDocument>(this);
        EventHandler? observer = null;
        observer = (_, _) =>
        {
            if (owner.TryGetTarget(out var projection)) projection.RaiseUndoStateChanged();
            else document.StateChanged -= observer;
        };
        document.StateChanged += observer;
    }

    private void PublishStructured(RichDocumentChangedEventArgs change)
    {
        var before = _snapshot;
        var previousProjection = StructuredProjection;
        if (change.Before.Nodes == change.After.Nodes && change.Before.Styles == change.After.Styles &&
            change.Before.DefaultCharacter == change.After.DefaultCharacter && change.Before.DefaultParagraph == change.After.DefaultParagraph &&
            change.Before.Assets == change.After.Assets)
        {
            if (previousProjection is not null) StructuredProjection = new(change.After, previousProjection);
            _snapshot = before.WithVersion(change.After.Revision.Version, change.After.Revision.Identity);
            Publish([], false);
            return;
        }
        StructuredProjection = ProjectStructuredSnapshot(change.After);
        _snapshot = StructuredProjection is { } projection ? RichTextDocumentSnapshot.CreateStructuredProjection(projection) :
            new RichTextDocumentSnapshot("").WithVersion(change.After.Revision.Version, change.After.Revision.Identity);
        var structural = StructuredRoot is null && (change.Before.Nodes.Values.Any(node => node is RichTable or RichList or RichField) ||
            change.After.Nodes.Values.Any(node => node is RichTable or RichList or RichField));
        var changes = CreateDelta(before, _snapshot).ToArray();
        var fieldChanged = (previousProjection?.Objects.Select(item => item.Object) ?? []).Concat(StructuredProjection?.Objects.Select(item => item.Object) ?? [])
            .Distinct().Any(id => (change.Before.Nodes.GetValueOrDefault(id) is RichField || change.After.Nodes.GetValueOrDefault(id) is RichField) &&
                change.Before.Nodes.GetValueOrDefault(id) != change.After.Nodes.GetValueOrDefault(id));
        Publish(changes, structural || fieldChanged || StructuredRoot is not null && changes.Length != 0);

        void Publish(RichTextChange[] delta, bool project)
        {
            _lastStructuredChange = new(before.Version, _snapshot.Version, (RichTextChangeOrigin)change.Options.Origin,
                [.. delta], change.Options.Tag, _structuredOrigin, before, _snapshot, undoDescription: change.Options.Description)
            { NativeCorrections = _structuredCorrections, RequiresStructuredProjection = project };
            InvalidateRtfCache();
            RaiseChanged(_lastStructuredChange, before, undoStateChanged: true);
        }
    }

    internal static CoreTextSelection ToStructuredSelection(RichTextProjection projection, TextSelectionState selection)
    {
        var anchor = projection.GetPoint(selection.Anchor) ?? throw new ArgumentException("The native selection addresses a structural separator.");
        var active = projection.GetPoint(selection.Active) ?? throw new ArgumentException("The native selection addresses a structural separator.");
        return new(anchor, active);
    }

    private RichTextChangeSet CommitStructuredChanges(IReadOnlyList<RichTextChange> changes, RichTextDocumentSnapshot candidate,
        RichTextEditOptions options, RichTextChangeOrigin origin, object? sourceToken, RichTextChangeSet? corrections = null)
    {
        var document = StructuredDocument!;
        var view = FindEditingView(sourceToken);
        var version = Version;
        _structuredOrigin = sourceToken;
        _structuredCorrections = corrections;
        try
        {
            void Apply(RichDocumentEdit edit)
            {
                ApplyStructuredText(edit, changes, view?.StructuredSession?.TypingCharacterFormat, StructuredScope, StructuredProjection);
                // Native fonts, proofing languages, and display overrides are not
                // authored typing attributes. Explicit formatting commands have
                // their own format-only transaction; text input uses session state.
                if (!changes.Any(change => change.Kind == RichTextChangeKind.Text) && changes.Count != 0)
                    ApplyStructuredFormatting(edit, candidate, changes, StructuredScope);
                if (view is not null)
                {
                    var projection = ProjectStructuredSnapshot(edit.Snapshot)!;
                    var selections = view.GetSelectionsAfterEdit(changes, projection.Text.Length);
                    edit.SetSelection(new RichTextSelectionSet(projection.Snapshot,
                        selections.Select(item => new RichTextSelectionItem(ToStructuredSelection(projection, new(item.Anchor, item.Active)))
                        { Id = item.Id, PreferredVisualX = item.PreferredVisualX }), selections.PrimaryIndex));
                }
            }
            var metadata = new RichEditOptions(options.UndoDescription, options.Tag, (TextChangeOrigin)origin);
            if (view?.StructuredSession is { } session)
            {
                if (view.IsReadOnly) return new(version, version, origin, [], options.Tag);
                var result = session.Edit(Apply, metadata);
                if (!result.Accepted) throw new InvalidOperationException($"The native rich edit was rejected: {result.Rejection}.");
            }
            else document.Edit(Apply, metadata);
            return Version == version ? new(version, version, origin, [], options.Tag) : _lastStructuredChange!;
        }
        finally { _structuredOrigin = null; _structuredCorrections = null; }
    }

    internal static void ApplyStructuredText(RichDocumentEdit edit, IEnumerable<RichTextChange> changes,
        RichCharacterStyle? typingFormat = null, RichTextViewScope? scope = null, RichTextProjection? projection = null)
    {
        var unchangedPrefix = int.MaxValue;
        foreach (var change in changes.OfType<RichTextTextChange>())
        {
            if (projection is null || change.OldRange.End > unchangedPrefix)
            {
                var snapshot = edit.Snapshot;
                projection = scope is null ? snapshot.ProjectText() : scope.Project(snapshot) ??
                    throw new InvalidOperationException("The native text scope was removed.");
            }
            var selection = projection.Paragraphs.IsEmpty && change.OldRange.IsEmpty ? scope!.StartSelection(projection) :
                (RichSelection)ToStructuredSelection(projection, new(change.OldRange.Start, change.OldRange.End));
            edit.ReplaceSelection(selection, change.InsertedText, typingFormat);
            unchangedPrefix = change.OldRange.Start;
            if (selection is not CoreTextSelection range || range.Anchor.Paragraph != range.Active.Paragraph ||
                change.InsertedText.AsSpan().ContainsAny('\r', '\n', '\u2028')) projection = null;
        }
    }

    internal static void ApplyStructuredFormatting(RichDocumentEdit edit, RichTextDocumentSnapshot candidate, IReadOnlyList<RichTextChange> changes, RichTextViewScope? scope = null)
    {
        var projection = scope is null ? edit.Snapshot.ProjectText() : scope.Project(edit.Snapshot) ?? throw new InvalidOperationException("The native text scope was removed.");
        var expected = RichTextDocumentSnapshot.CreateStructuredProjection(projection);
        foreach (var change in changes.Where(change => change.Kind == RichTextChangeKind.CharacterFormat))
            foreach (var paragraph in projection.Paragraphs)
            {
                var start = Math.Max(change.NewRange.Start, paragraph.Range.Start);
                var end = Math.Min(change.NewRange.End, paragraph.Range.End);
                if (start >= end) continue;
                foreach (var run in candidate.Runs.Where(run => run.End > start && run.Start < end))
                {
                    var first = Math.Max(start, run.Start); var last = Math.Min(end, run.End);
                    if (run.Format == expected.GetCharacterFormat(first)) continue;
                    var position = paragraph.Range.Start;
                    foreach (var id in projection.Snapshot.Get<RichParagraph>(paragraph.Paragraph).Inlines)
                    {
                        var inline = projection.Snapshot.Get<RichInline>(id);
                        var next = position + RichDocumentSnapshot.InlineLength(inline);
                        var from = Math.Max(first, position); var to = Math.Min(last, next);
                        if (from < to)
                            edit.SetCharacterFormat(new(projection.Story, paragraph.Paragraph, from - paragraph.Range.Start), to - from,
                                inline.Format.Overlay(CharacterOverrides(expected.GetCharacterFormat(from), run.Format)));
                        position = next;
                        if (position >= last) break;
                    }
                }
            }
        var unsupported = changes.FirstOrDefault(change => change.Kind is not (RichTextChangeKind.Text or RichTextChangeKind.CharacterFormat or RichTextChangeKind.ParagraphFormat));
        if (unsupported is not null) throw new InvalidOperationException("Use structured document commands for authored objects, resources, lists, and defaults.");
        foreach (var change in changes.Where(change => change.Kind == RichTextChangeKind.ParagraphFormat))
            foreach (var paragraph in projection.Paragraphs.Where(paragraph => paragraph.Range.End >= change.NewRange.Start && paragraph.Range.Start <= change.NewRange.End))
                if (candidate.GetParagraphFormat(paragraph.Range.Start) != expected.GetParagraphFormat(paragraph.Range.Start))
                    edit.SetParagraphFormat(paragraph.Paragraph, projection.Snapshot.Get<RichParagraph>(paragraph.Paragraph).Format.Overlay(
                        ParagraphOverrides(expected.GetParagraphFormat(paragraph.Range.Start), candidate.GetParagraphFormat(paragraph.Range.Start))));
    }

    internal static RichCharacterStyle CharacterOverrides(RichTextCharacterFormat before, RichTextCharacterFormat after)
    {
        var value = ToStructured(after);
        return new()
        {
            FontFamily = Equals(before.FontFamily, after.FontFamily) ? default : value.FontFamily,
            FontSize = Equals(before.FontSize, after.FontSize) ? default : value.FontSize,
            Bold = Equals(before.Bold, after.Bold) ? default : value.Bold,
            Italic = Equals(before.Italic, after.Italic) ? default : value.Italic,
            Underline = Equals(before.Underline, after.Underline) ? default : value.Underline,
            UnderlineColor = Equals(before.UnderlineColor, after.UnderlineColor) ? default : value.UnderlineColor,
            Strike = Equals(before.Strikethrough, after.Strikethrough) ? default : value.Strike,
            Foreground = Equals(before.ForegroundColor, after.ForegroundColor) ? default : value.Foreground,
            Background = Equals(before.BackgroundColor, after.BackgroundColor) ? default : value.Background,
            VerticalPosition = before.Script == after.Script && before.BaselineOffset == after.BaselineOffset ? default : value.VerticalPosition,
            CharacterSpacing = Equals(before.CharacterSpacing, after.CharacterSpacing) ? default : value.CharacterSpacing,
            HorizontalScalePercent = before.HorizontalScale == after.HorizontalScale ? default : value.HorizontalScalePercent,
            Shading = before.Shading == after.Shading && Equals(before.ShadingForegroundColor, after.ShadingForegroundColor) &&
                Equals(before.ShadingBackgroundColor, after.ShadingBackgroundColor) ? default : value.Shading,
            SmallCaps = Equals(before.SmallCaps, after.SmallCaps) ? default : value.SmallCaps,
            AllCaps = Equals(before.AllCaps, after.AllCaps) ? default : value.AllCaps,
            Outline = Equals(before.Outline, after.Outline) ? default : value.Outline,
            Shadow = Equals(before.Shadow, after.Shadow) ? default : value.Shadow,
            Hidden = Equals(before.Hidden, after.Hidden) ? default : value.Hidden,
            Language = Equals(before.LanguageTag, after.LanguageTag) ? default : value.Language,
            Direction = Equals(before.Direction, after.Direction) ? default : value.Direction,
        };
    }

    internal static RichCharacterStyle ToStructured(RichTextCharacterFormat value) => new()
    {
        FontFamily = value.FontFamily, FontSize = value.FontSize is { } size ? RichFontSize.FromPoints(size) : null,
        Bold = value.Bold, Italic = value.Italic,
        Underline = value.Underline switch { RichTextUnderlineStyle.Single => RichUnderline.Single, RichTextUnderlineStyle.Double => RichUnderline.Double,
            RichTextUnderlineStyle.Dotted => RichUnderline.Dotted, RichTextUnderlineStyle.Dash => RichUnderline.Dashed,
            RichTextUnderlineStyle.DashDot => RichUnderline.DashDot, RichTextUnderlineStyle.DashDotDot => RichUnderline.DashDotDot,
            RichTextUnderlineStyle.Thick => RichUnderline.Thick, RichTextUnderlineStyle.DoubleWave => RichUnderline.DoubleWave,
            RichTextUnderlineStyle.HeavyWave => RichUnderline.HeavyWave, RichTextUnderlineStyle.LongDash => RichUnderline.LongDash,
            RichTextUnderlineStyle.Wave => RichUnderline.Wave, RichTextUnderlineStyle.Words => RichUnderline.Words, _ => RichUnderline.None },
        UnderlineColor = Color(value.UnderlineColor), Foreground = Color(value.ForegroundColor), Background = Color(value.BackgroundColor),
        Strike = value.Strikethrough switch { RichTextStrikethroughStyle.Single => RichStrike.Single, RichTextStrikethroughStyle.Double => RichStrike.Double, _ => RichStrike.None },
        VerticalPosition = value.BaselineOffset != 0 ? RichVerticalPosition.Offset(checked((int)Math.Round(value.BaselineOffset * 2, MidpointRounding.AwayFromZero))) :
            value.Script switch { RichTextScript.Subscript => RichVerticalPosition.Subscript, RichTextScript.Superscript => RichVerticalPosition.Superscript, _ => RichVerticalPosition.Normal },
        CharacterSpacing = RichLength.FromPoints(value.CharacterSpacing), SmallCaps = value.SmallCaps, AllCaps = value.AllCaps,
        HorizontalScalePercent = Math.Max(1, checked((int)Math.Round(value.HorizontalScale * 100, MidpointRounding.AwayFromZero))),
        Outline = value.Outline, Shadow = value.Shadow, Hidden = value.Hidden, Language = value.LanguageTag,
        Direction = Direction(value.Direction),
        Shading = ToShading(value.Shading, value.ShadingForegroundColor, value.ShadingBackgroundColor),
    };
    internal static RichParagraphStyle ParagraphOverrides(RichTextParagraphFormat before, RichTextParagraphFormat after)
    {
        var value = ToStructured(after);
        return new()
        {
            Alignment = Equals(before.Alignment, after.Alignment) ? default : value.Alignment,
            Direction = Equals(before.Direction, after.Direction) ? default : value.Direction,
            LeadingIndent = Equals(before.LeadingIndent, after.LeadingIndent) ? default : value.LeadingIndent,
            TrailingIndent = Equals(before.TrailingIndent, after.TrailingIndent) ? default : value.TrailingIndent,
            FirstLineIndent = Equals(before.FirstLineIndent, after.FirstLineIndent) ? default : value.FirstLineIndent,
            SpaceBefore = Equals(before.SpaceBefore, after.SpaceBefore) ? default : value.SpaceBefore,
            SpaceAfter = Equals(before.SpaceAfter, after.SpaceAfter) ? default : value.SpaceAfter,
            Background = Equals(before.BackgroundColor, after.BackgroundColor) ? default : value.Background,
            LineSpacing = before.LineSpacingRule == after.LineSpacingRule && before.LineSpacing == after.LineSpacing ? default : value.LineSpacing,
            TabStops = before.TabStops.AsSpan().SequenceEqual(after.TabStops.AsSpan()) ? default : value.TabStops,
            Hyphenation = before.Hyphenation == after.Hyphenation ? default : value.Hyphenation,
            Border = before.Border == after.Border ? default : value.Border,
            Shading = before.Shading == after.Shading && Equals(before.ShadingForegroundColor, after.ShadingForegroundColor) &&
                Equals(before.ShadingBackgroundColor, after.ShadingBackgroundColor) ? default : value.Shading,
        };
    }

    internal static RichParagraphStyle ToStructured(RichTextParagraphFormat value) => new()
    {
        Alignment = value.Alignment switch { RichTextAlignment.Center => RichAlignment.Center, RichTextAlignment.Right => RichAlignment.Right,
            RichTextAlignment.Justified => RichAlignment.Justify, RichTextAlignment.Distributed => RichAlignment.Distributed, _ => RichAlignment.Left },
        Direction = Direction(value.Direction), LeadingIndent = RichLength.FromPoints(value.LeadingIndent), TrailingIndent = RichLength.FromPoints(value.TrailingIndent),
        FirstLineIndent = RichLength.FromPoints(value.FirstLineIndent), SpaceBefore = RichLength.FromPoints(value.SpaceBefore), SpaceAfter = RichLength.FromPoints(value.SpaceAfter),
        Background = Color(value.BackgroundColor),
        LineSpacing = value.LineSpacingRule switch
        {
            RichTextLineSpacingRule.Single => RichLineSpacing.Multiple(1), RichTextLineSpacingRule.OneAndHalf => RichLineSpacing.Multiple(1.5),
            RichTextLineSpacingRule.Double => RichLineSpacing.Multiple(2), RichTextLineSpacingRule.Multiple => RichLineSpacing.Multiple(value.LineSpacing),
            RichTextLineSpacingRule.AtLeast => RichLineSpacing.AtLeast(RichLength.FromPoints(value.LineSpacing)),
            RichTextLineSpacingRule.Exactly => RichLineSpacing.Exactly(RichLength.FromPoints(value.LineSpacing)), _ => RichLineSpacing.Automatic,
        },
        TabStops = new RichTabStops(value.TabStops.Select(tab => new RichTabStop(RichLength.FromPoints(tab.Position),
            (RichTabAlignment)tab.Alignment, (RichTabLeader)tab.Leader))),
        Hyphenation = value.Hyphenation,
        Border = value.Border is { Sides: not RichTextBorderSides.None, Style: not RichTextBorderStyle.None } border ?
            new RichBorder((RichBorderSides)border.Sides, border.Style switch
            { RichTextBorderStyle.Double => RichBorderStyle.Double, RichTextBorderStyle.Dotted => RichBorderStyle.Dotted,
                RichTextBorderStyle.Dashed => RichBorderStyle.Dashed, _ => RichBorderStyle.Single }, RichLength.FromPoints(border.Width), Color(border.Color)) : null,
        Shading = ToShading(value.Shading, value.ShadingForegroundColor, value.ShadingBackgroundColor),
    };
    private static RichColor? Color(Color? value) => value is null ? null : new((byte)Math.Round(value.Red * 255), (byte)Math.Round(value.Green * 255), (byte)Math.Round(value.Blue * 255));
    private static RichShading? ToShading(int amount, Color? foreground, Color? background) =>
        amount == 0 && foreground is null && background is null ? null : new(amount, Color(foreground), Color(background));
    private static RichDirection Direction(RichTextDirection value) => value switch
    { RichTextDirection.LeftToRight => RichDirection.LeftToRight, RichTextDirection.RightToLeft => RichDirection.RightToLeft, _ => RichDirection.Automatic };
}
