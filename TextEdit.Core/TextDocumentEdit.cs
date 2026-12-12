using System.Collections.Immutable;

namespace TextEdit.Core;

/// <summary>A recorded text replacement with shared, immutable inserted and removed content.</summary>
public sealed class TextChange
{
    internal TextChange(TextSpan range, TextSnapshot removed, TextSnapshot inserted)
    {
        OldSpan = range;
        Removed = removed;
        Inserted = inserted;
    }
    /// <summary>Gets the replaced range in coordinates after preceding changes.</summary>
    public TextSpan OldSpan { get; }
    /// <summary>Gets the inserted range in coordinates after this change.</summary>
    public TextSpan NewSpan => new(OldSpan.Start, Inserted.Length);
    /// <summary>Gets the immutable removed text, retained for inverse operations.</summary>
    public TextSnapshot Removed { get; }
    /// <summary>Gets the immutable inserted text.</summary>
    public TextSnapshot Inserted { get; }
    internal bool NormalizesLineEnding { get; init; }
    internal TextChange Invert() => new(NewSpan, Inserted, Removed) { NormalizesLineEnding = NormalizesLineEnding };
}

/// <summary>Builds sequential plain-text changes without mutating the live document.</summary>
public sealed class TextDocumentEdit
{
    private bool _open = true;
    private TextSnapshot _snapshot;
    private readonly List<TextChange> _changes = [];
    private TextSelectionSet? _selections;
    internal TextDocumentEdit(TextSnapshot snapshot) => _snapshot = snapshot;

    /// <summary>Gets the candidate after all preceding operations.</summary>
    public TextSnapshot Snapshot { get { VerifyOpen(); return _snapshot; } }

    /// <summary>Replaces a bounded UTF-16 range without normalizing line endings.</summary>
    public void Replace(TextSpan range, string text)
    {
        VerifyOpen();
        _snapshot = _snapshot.Replace(range, text, _changes);
    }

    /// <summary>Inserts text at an exact UTF-16 offset.</summary>
    public void Insert(int position, string text) => Replace(new(position, 0), text);
    /// <summary>Deletes a bounded UTF-16 range.</summary>
    public void Delete(TextSpan range) => Replace(range, "");

    /// <summary>Explicitly replaces every logical line terminator with LF, CRLF, or CR in this transaction.</summary>
    /// <remarks>Text outside terminators is unchanged. The operation participates in ordinary document undo.</remarks>
    public void NormalizeLineEndings(string lineEnding)
    {
        VerifyOpen();
        if (lineEnding is not ("\n" or "\r\n" or "\r"))
            throw new ArgumentException("Use LF, CRLF, or CR.", nameof(lineEnding));
        var first = _changes.Count;
        var lf = TextSnapshot.FromText("\n");
        var cr = TextSnapshot.FromText("\r");
        var pair = TextSnapshot.FromText("\r\n");
        var ending = lineEnding switch { "\n" => lf, "\r" => cr, _ => pair };
        foreach (var line in _snapshot.GetLines())
        {
            if (line.LineBreakLength == 0) break;
            var old = line.LineBreakLength == 2 ? pair : _snapshot[line.Span.End] == '\r' ? cr : lf;
            if (old != ending)
                _changes.Add(new(new(line.Span.End, old.Length), old, ending) { NormalizesLineEnding = true });
        }
        if (_changes.Count == first) return;
        _changes.Reverse(first, _changes.Count - first);
        _snapshot = _snapshot.NormalizeLineEndings(lineEnding);
    }

    /// <summary>Applies disjoint replacements in the current candidate's original coordinates. Same-position insertions retain caller order.</summary>
    public void ReplaceBatch(IEnumerable<TextReplacement> replacements)
    {
        VerifyOpen();
        ArgumentNullException.ThrowIfNull(replacements);
        var supplied = replacements.ToArray();
        foreach (var item in supplied)
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(item.Text);
            item.Range.Validate(_snapshot.Length);
        }
        var edits = supplied.Select((edit, order) => (Edit: edit, Order: order)).OrderBy(item => item.Edit.Range.Start)
            .ThenBy(item => item.Order).ToArray();
        for (var i = 1; i < edits.Length; i++)
        {
            var before = edits[i - 1].Edit.Range;
            var after = edits[i].Edit.Range;
            if (after.Start < before.End || after.Start == before.Start && (!before.IsEmpty || !after.IsEmpty))
                throw new ArgumentException("Batch replacements cannot overlap.", nameof(replacements));
        }
        foreach (var item in edits.Reverse())
            Replace(item.Edit.Range, item.Edit.Text);
    }

    /// <summary>Sets the invoking session's selection in final candidate coordinates.</summary>
    public void SetSelections(TextSelectionSet selections)
    {
        VerifyOpen();
        ArgumentNullException.ThrowIfNull(selections);
        _selections = selections;
    }

    private void VerifyOpen()
    {
        if (!_open)
            throw new InvalidOperationException("A document edit is valid only during its transaction callback.");
    }

    internal (TextSnapshot Snapshot, ImmutableArray<TextChange> Changes, TextSelectionSet? Selections) Finish()
    {
        _open = false;
        _selections?.Validate(_snapshot);
        return (_snapshot, [.. _changes], _selections);
    }

    internal void Close() => _open = false;
}
