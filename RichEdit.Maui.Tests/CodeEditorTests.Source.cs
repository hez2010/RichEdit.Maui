using CodeEdit.Maui;
using Microsoft.UI.Text;

namespace RichEdit.Maui.Tests;

public partial class CodeEditorTests
{
    [Fact]
    public Task CheckedSourceEditsRejectResultsAfterSelectionMoves() => WindowsTestHost.RunAsync(() =>
    {
        var editor = new CodeEditor { Document = new("name"), SelectedRange = new(4, 0) };
        var revision = editor.Document.Revision;
        var generation = editor.SelectionGeneration;
        editor.SelectedRange = new(0, 0);
        Assert.False(editor.TryApplyEdits(revision, (TextReplacement[])[new(new(0, 4), "stale")], expectedSelectionGeneration: generation));
        Assert.Equal("name", editor.Document.Text);
        Assert.True(editor.TryApplyEdits(revision, (TextReplacement[])[new(new(0, 4), "fresh")], expectedSelectionGeneration: editor.SelectionGeneration));
        editor.Undo();
        Assert.Equal("name", editor.Document.Text);
    });

    [Fact]
    public Task UnchangedNativeReadbackPreservesSelectedMixedEndings() => WindowsTestHost.RunAsync(() =>
    {
        using var fixture = new CodeEditorFixture("a\r\nb\rc\n");
        var editor = fixture.Editor;
        editor.SelectAll();
        var source = editor.TextView.RestoreNativeSource(RichTextDocumentSnapshot.FromPlainText("a\nb\nc\n"), new(0, 6));
        Assert.Same(editor.TextView.Document.CurrentSnapshot, source.Snapshot);
        Assert.Equal(new TextSelectionState(0, 7), source.Selection);
        Assert.False(editor.CanUndo);
    });

    [Fact]
    public Task NativeSourceLimitCountsExactCrLfCodeUnits() => WindowsTestHost.RunAsync(() =>
    {
        using var fixture = new CodeEditorFixture("a\r\nb");
        var editor = fixture.Editor;
        editor.MaxLength = 4;
        editor.SelectedRange = new(4, 0);
        fixture.Handler.PlatformView.Document.Selection.TypeText("x");
        Assert.Equal("a\r\nb", editor.Document.Text);
        Assert.False(editor.CanUndo);
        Assert.Equal(new TextSpan(4, 0), editor.SelectedRange);
    });

    [Fact]
    public Task SourceNoOpReplacementUpdatesSelectionWithoutCreatingHistory() => WindowsTestHost.RunAsync(() =>
    {
        var editor = new CodeEditor { Document = new("same\r\n"), SelectedRange = new(0, 4) };
        editor.Selection.ReplaceText("same");
        Assert.Equal(new TextSpan(4, 0), editor.SelectedRange);
        Assert.False(editor.CanUndo);
        Assert.True(editor.TryApplyEdits(editor.Document.Revision, [], new(6, 6)));
        Assert.Equal(new TextSpan(6, 0), editor.SelectedRange);
        Assert.False(editor.CanUndo);
    });

    [Fact]
    public Task MixedEndingsUseCanonicalOffsetsThroughNativeTypingAndUndo() => WindowsTestHost.RunAsync(() =>
    {
        using var fixture = new CodeEditorFixture("a\r\nb\rc\n");
        var editor = fixture.Editor;
        var source = editor.Document;
        editor.SelectedRange = new(4, 0);
        Assert.Equal(3, fixture.Handler.PlatformView.Document.Selection.StartPosition);
        using var tracked = source.Tracking.TrackPosition(5);
        var observations = new List<string>();
        source.Changed += (_, change) =>
        {
            Assert.Same(change.After, editor.TextView.Document.CurrentSnapshot.TextBuffer);
            Assert.Equal(source.Revision, editor.TextView.Document.Revision);
            Assert.Equal(new TextSpan(6, 0), editor.SelectedRange);
            observations.Add(change.After.ToString());
        };
        fixture.Handler.PlatformView.Document.Selection.TypeText("XY");
        Assert.Equal(new[] { "a\r\nbXY\rc\n" }, observations);
        Assert.Equal(7, tracked.Position);
    });

    [Fact]
    public Task SourceNewlinePolicyAndIndentationCommitTogetherAcrossCarets() => WindowsTestHost.RunAsync(() =>
    {
        using var fixture = new CodeEditorFixture("  a\r\n    b");
        var editor = fixture.Editor;
        editor.NewLine = "\r\n";
        editor.Selections = new((TextSelection[])[new(3, 3), new(10, 10)]);
        var changes = 0;
        editor.ContentChanged += (_, _) => changes++;
        fixture.Handler.PlatformView.Document.Selection.TypeText("\r");
        Assert.Equal("  a\r\n  \r\n    b\r\n    ", editor.Document.Text);
        Assert.Equal(1, changes);
        Assert.Equal(new[] { 7, 20 }, editor.Selections.Select(selection => selection.Active));
        editor.Undo();
        Assert.Equal("  a\r\n    b", editor.Document.Text);
        Assert.False(editor.CanUndo);
        Assert.Equal(new[] { 3, 10 }, editor.Selections.Select(selection => selection.Active));
    });

    [Fact]
    public Task ExactSourceEditsCanSplitCrLfAndKeepTheNativeMapCoherent() => WindowsTestHost.RunAsync(() =>
    {
        using var fixture = new CodeEditorFixture("a\r\nb");
        var editor = fixture.Editor;
        editor.Document.Edit(edit => edit.InsertText(2, "x"));
        Assert.Equal("a\rx\nb", editor.Document.Text);
        Assert.Equal(3, editor.LineCount);
        editor.SelectedRange = new(4, 1);
        fixture.Handler.PlatformView.Document.Selection.GetText(TextGetOptions.None, out var selected);
        Assert.Equal("b", selected);
        editor.Selection.ReplaceText("B\r\nC");
        Assert.Equal("a\rx\nB\r\nC", editor.Document.Text);
        editor.Undo();
        editor.Undo();
        Assert.Equal("a\r\nb", editor.Document.Text);
    });

    [Fact]
    public Task SourceClipboardPreservesMixedEndingsAndDistributesSelections() => WindowsTestHost.RunClipboardAsync(async () =>
    {
        using var fixture = new CodeEditorFixture("a\r\nb\rc\n");
        var editor = fixture.Editor;
        editor.Selections = new((TextSelection[])[new(0, 3), new(3, 7)]);
        // Touching selections normalize to one selection; use distinct ranges for distribution.
        editor.Selections = new((TextSelection[])[new(0, 3), new(4, 7)]);
        await editor.CopyAsync();
        editor.Document = new("XY");
        editor.Selections = new((TextSelection[])[new(0, 0), new(2, 2)]);
        await editor.PasteAsync();
        Assert.Equal("a\r\nXY\rc\n", editor.Document.Text);
        editor.Undo();
        Assert.Equal("XY", editor.Document.Text);
    });

    [Fact]
    public Task SourceCompositionHoldsTheCanonicalLeaseAndCommitsOnce() => WindowsTestHost.RunAsync(() =>
    {
        var editor = new CodeEditor { Document = new("a\r\nb") };
        var view = editor.TextView;
        editor.SelectedRange = new(4, 0);
        view.SetCompositionState(new(true, new(4, 1)));
        view.UpdateDocumentFromPlatform(RichTextDocumentSnapshot.CreateSourceProjection(TextSnapshot.FromText("a\r\nbx")),
            5, 0, new object());
        Assert.Equal("a\r\nb", editor.Document.Text);
        Assert.Throws<InvalidOperationException>(() => editor.Document.Edit(edit => edit.InsertText(0, "other")));
        Assert.Throws<InvalidOperationException>(() => editor.Document.CaptureSave());
        view.SetCompositionState(default);
        Assert.Equal("a\r\nbx", editor.Document.Text);
        editor.Undo();
        Assert.Equal("a\r\nb", editor.Document.Text);
    });

    [Fact]
    public Task ThrowingSelectionObserverCannotSplitTheDocumentBinding() => WindowsTestHost.RunAsync(() =>
    {
        var first = new CodeDocument("12345");
        var second = new CodeDocument("x");
        var editor = new CodeEditor { Document = first, SelectedRange = new(5, 0) };
        static void Fail(object? sender, RichTextSelectionChangedEventArgs args) => throw new InvalidOperationException();
        editor.SelectionChanged += Fail;
        Assert.Throws<InvalidOperationException>(() => editor.Document = second);
        editor.SelectionChanged -= Fail;
        Assert.Same(second, editor.Document);
        Assert.Same(second, editor.GetValue(CodeEditor.DocumentProperty));
        editor.ReplaceSelections("?");
        Assert.Equal("x?", second.Text);
        Assert.Equal("12345", first.Text);
    });

    [Fact]
    public Task DeleteBetweenIdenticalLettersAlsoDeletesForwardAtPeers() => WindowsTestHost.RunAsync(() =>
    {
        using var fixture = new CodeEditorFixture("aaBC");
        var editor = fixture.Editor;
        editor.Selections = new((TextSelection[])[new(1, 1), new(3, 3)]);
        fixture.Handler.PlatformView.Document.Selection.Delete(TextRangeUnit.Character, 1);
        Assert.Equal("aB", editor.Document.Text);
        Assert.Equal(1, editor.Selections.Primary.Active);
    });

    [Theory]
    [InlineData("a\r\n\nb", 3, "a\nb")]
    [InlineData("a\n\r\nb", 2, "a\r\nb")]
    public Task BackspacePreservesTheUnselectedLineEnding(string source, int caret, string expected) => WindowsTestHost.RunAsync(() =>
    {
        using var fixture = new CodeEditorFixture(source);
        fixture.Editor.SelectedRange = new(caret, 0);
        fixture.Handler.PlatformView.Document.Selection.Delete(TextRangeUnit.Character, -1);
        Assert.Equal(expected, fixture.Editor.Document.Text);
        fixture.Editor.Undo();
        Assert.Equal(source, fixture.Editor.Document.Text);
    });

    [Fact]
    public Task ReturningToTheSameSourceRejectsWorkForAnEarlierCaret() => WindowsTestHost.RunAsync(() =>
    {
        var source = new CodeDocument("abc");
        var editor = new CodeEditor { Document = source };
        var generation = editor.SelectionGeneration;
        editor.Document = new("xyz");
        editor.SelectedRange = new(3, 0);
        editor.Document = source;
        Assert.False(editor.TryApplyEdits(source.Revision, [], expectedSelectionGeneration: generation));
    });

    [Theory]
    [InlineData("a\r", 2, "\n", "a\r\r\n", 4)]
    [InlineData("a\n", 1, "\r", "a\r\n\n", 3)]
    public Task InsertedBreakDoesNotAbsorbItsNeighbor(string text, int caret, string ending, string expected, int after) =>
        WindowsTestHost.RunAsync(() =>
        {
            var editor = new CodeEditor { Document = new(text), NewLine = ending, SelectedRange = new(caret, 0) };
            var restored = editor.TextView.RestoreNativeSource(RichTextDocumentSnapshot.FromPlainText("a\n\n"),
                new(caret + 1, caret + 1), new(caret, 0));
            Assert.Equal(expected, restored.Snapshot.Text);
            Assert.Equal(after, restored.Selection.Active);
            editor.InsertNewLine();
            Assert.Equal(expected, editor.Document.Text);
            Assert.Equal(3, editor.LineCount);
        });

    [Fact]
    public Task AccessibilityValueRoundTripsExactSourceEndings() => WindowsTestHost.RunAsync(() =>
    {
        using var fixture = new CodeEditorFixture("a\r\nb\rc");
        var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(fixture.Handler.PlatformView);
        var value = (Microsoft.UI.Xaml.Automation.Provider.IValueProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Value);
        value.SetValue(value.Value);
        Assert.Equal("a\r\nb\rc", fixture.Editor.Document.Text);
        Assert.False(fixture.Editor.Document.IsModified);
        value.SetValue("a\rb\r\nc");
        Assert.Equal("a\rb\r\nc", fixture.Editor.Document.Text);
    });

    [Fact]
    public Task BackspaceAtPeersHandlesLineBreaksFollowingUnicode() => WindowsTestHost.RunAsync(() =>
    {
        using var fixture = new CodeEditorFixture("é\nab");
        fixture.Editor.Selections = new((TextSelection[])[new(2, 2), new(4, 4)], 1);
        fixture.Handler.PlatformView.Document.Selection.Delete(TextRangeUnit.Character, -1);
        Assert.Equal("éa", fixture.Editor.Document.Text);
    });

    [Fact]
    public Task NativeBackspaceMergesAdjacentTargetsBeforeVirtualSpacePlanning() => WindowsTestHost.RunAsync(() =>
    {
        var editor = new CodeEditor { Document = new("abcd") };
        editor.Selections = new((TextSelection[])[new(1, 1), new(2, 2), new(4, 4) { AnchorVirtualSpaces = 1, ActiveVirtualSpaces = 1 }]);
        var view = editor.TextView;
        view.UpdateDocumentFromPlatform(RichTextDocumentSnapshot.CreateSourceProjection(TextSnapshot.FromText("bcd")), 0, 0, view.EditSourceToken);
        Assert.Equal("cd", editor.Document.Text);
        Assert.Equal(2, editor.Selections.Count);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task InputModeTransitionsSeparateTypingHistory(bool compose) => WindowsTestHost.RunAsync(() =>
    {
        var editor = new CodeEditor();
        var view = editor.TextView;
        void Type(string text) => view.UpdateDocumentFromPlatform(
            RichTextDocumentSnapshot.CreateSourceProjection(TextSnapshot.FromText(text)), text.Length, 0, view.EditSourceToken);
        if (compose) view.SetCompositionState(new(true, null));
        Type("a");
        if (compose) view.SetCompositionState(default);
        else { editor.IsReadOnly = true; editor.IsReadOnly = false; }
        Type("ab");
        editor.Undo();
        Assert.Equal("a", editor.Document.Text);
    });

    [Fact]
    public void SourceObserverFailuresDoNotSuppressLaterBindings()
    {
        var document = new CodeDocument();
        string? text = null;
        var properties = new List<string?>();
        document.Changed += (_, _) => throw new InvalidOperationException();
        document.Changed += (_, args) => text = args.After.ToString();
        document.PropertyChanged += (_, _) => throw new InvalidOperationException();
        document.PropertyChanged += (_, args) => properties.Add(args.PropertyName);
        Assert.Throws<AggregateException>(() => document.Edit(edit => edit.InsertText(0, "a")));
        Assert.Equal("a", text);
        Assert.Contains(nameof(CodeDocument.IsModified), properties);
        Assert.Contains(nameof(CodeDocument.Text), properties);
    }

    [Fact]
    public Task RebindingObservesEachCurrentSourceChangeOnce() => WindowsTestHost.RunAsync(() =>
    {
        var first = new CodeDocument();
        var editor = new CodeEditor { Document = first };
        var changes = new List<string>();
        editor.ContentChanged += (_, change) => changes.Add(change.After.ToString());
        editor.Document = new();
        first.Edit(edit => edit.InsertText(0, "old"));
        editor.ReplaceSelections("new");
        editor.Document = first;
        first.Edit(edit => edit.InsertText(3, "!"));
        Assert.Equal(new[] { "new", "old!" }, changes);
    });

    [Fact]
    public Task SelectionTextBindingUpdatesWhenTheRangeSurvivesRebinding() => WindowsTestHost.RunAsync(() =>
    {
        var editor = new CodeEditor { Document = new("abc"), SelectedRange = new(0, 1) };
        string? observed = null;
        editor.Selection.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(editor.Selection.Text)) observed = editor.Selection.Text;
        };
        editor.Document = new("xyz");
        Assert.Equal("x", observed);
    });
}
