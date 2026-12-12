using System.Collections.Immutable;

namespace RichEdit.Core;

public sealed partial class RichDocumentEdit
{
    /// <summary>Inserts self-contained fragment blocks into a story, list item, or cell, remapping all document-owned identities.</summary>
    /// <remarks>Fragment defaults become a private imported base style, so destination defaults cannot change the copied appearance.</remarks>
    public ImmutableArray<RichNodeId> InsertFragment(RichNodeId parent, int index, RichDocumentFragment fragment)
    {
        VerifyOpen();
        ArgumentNullException.ThrowIfNull(fragment);
        var destination = Blocks(Get<RichNode>(parent));
        if (index < 0 || index > destination.Count) throw new ArgumentOutOfRangeException(nameof(index));
        var content = fragment.Content;
        var nodes = content.Nodes.Keys.Where(id => id != content.Body).ToDictionary(id => id, _ => Allocate());
        var assets = content.Assets.Keys.ToDictionary(id => id, _ => new RichAssetId(Allocate().Value));
        var importer = new StyleImporter(_styles);
        var baseStyle = new RichStyleDefinition(default, "Imported defaults", RichStyleKind.Paragraph)
        {
            Character = Rtf.RtfStyleState.Restore(content.DefaultCharacter.Apply(new()), 0, 0, 0),
            Paragraph = Rtf.RtfStyleState.Restore(content.DefaultParagraph.Apply(new()), 0, 0, 0),
        };
        var defaults = importer.GetOrAdd(baseStyle);
        var styles = importer.Import(content.Styles, defaults);
        _styles = importer.Finish();
        foreach (var asset in content.Assets.Values) _assets.Add(assets[asset.Id], asset with { Id = assets[asset.Id] });
        var bookmarkNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedNames = _bookmarks.Values.Select(value => value.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var bookmark in content.Bookmarks.Values)
        {
            var name = bookmark.Name;
            for (var suffix = 2; !usedNames.Add(name); suffix++)
            {
                var number = "_" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                name = bookmark.Name[..Math.Min(bookmark.Name.Length, 40 - number.Length)] + number;
            }
            bookmarkNames.Add(bookmark.Name, name);
        }
        foreach (var node in content.Nodes.Values)
        {
            if (node is RichStory) continue;
            RichNode copy = node switch
            {
                RichParagraph p => p with { Inlines = Map(p.Inlines), Style = p.Style is { } style ? styles[style] : defaults },
                RichList list => list with { Items = Map(list.Items) },
                RichListItem item => item with { Blocks = Map(item.Blocks) },
                RichTable table => table with { Rows = Map(table.Rows) },
                RichTableRow row => row with { Cells = Map(row.Cells) },
                RichTableCell cell => cell with { Blocks = Map(cell.Blocks) },
                RichImage image => image with { Asset = assets[image.Asset] },
                RichField field => field with { Instruction = Rtf.RtfFieldSyntax.RemapBookmarkReferences(field.Instruction, bookmarkNames) },
                _ => node,
            };
            copy = copy with { Id = nodes[node.Id], Parent = node.Parent == content.Body ? parent : nodes[node.Parent!.Value] };
            if (copy is RichInline inline)
            {
                var link = inline.Link;
                if (link is not null && link.Target.StartsWith('#') && bookmarkNames.TryGetValue(link.Target[1..], out var name)) link = link with { Target = "#" + name };
                copy = inline with { Style = inline.Style is { } style ? styles[style] : null, Link = link };
            }
            _nodes.Add(copy.Id, copy);
        }
        foreach (var bookmark in content.Bookmarks.Values)
        {
            var id = new RichAnnotationId(Allocate().Value);
            _bookmarks.Add(id, bookmark with { Id = id, Name = bookmarkNames[bookmark.Name], Range = MapRange(bookmark.Range) });
        }
        foreach (var comment in content.Comments.Values)
        {
            var id = new RichAnnotationId(Allocate().Value);
            _comments.Add(id, comment with { Id = id, Range = MapRange(comment.Range) });
        }
        var blocks = content.Get<RichStory>(content.Body).Blocks.Select(id => nodes[id]).ToImmutableArray();
        SetBlocks(parent, destination.InsertRange(index, blocks));
        return blocks;

        ImmutableList<RichNodeId> Map(ImmutableList<RichNodeId> values) => values.Select(id => nodes[id]).ToImmutableList();
        RichTextSelection? MapRange(RichTextSelection? range) => range is null ? null : new(
            range.Anchor with { Story = _body, Paragraph = nodes[range.Anchor.Paragraph] }, range.Active with { Story = _body, Paragraph = nodes[range.Active.Paragraph] });
    }

    private sealed class StyleImporter(RichStyleSheet destination)
    {
        private readonly ImmutableDictionary<RichStyleId, RichStyleDefinition>.Builder _definitions = destination.Definitions.ToBuilder();
        private int _next = 1;

        private RichStyleId Allocate()
        {
            while (_next <= short.MaxValue && _definitions.ContainsKey(new(_next))) _next++;
            if (_next > short.MaxValue) throw new InvalidOperationException("The fragment exceeds the RTF stylesheet capacity.");
            return new(_next++);
        }

        internal RichStyleId GetOrAdd(RichStyleDefinition definition)
        {
            foreach (var existing in _definitions.Values)
                if (existing == definition with { Id = existing.Id }) return existing.Id;
            var id = Allocate();
            _definitions.Add(id, definition with { Id = id });
            return id;
        }

        internal Dictionary<RichStyleId, RichStyleId> Import(RichStyleSheet source, RichStyleId defaults)
        {
            var mapped = new Dictionary<RichStyleId, RichStyleId>();
            if (source.Definitions.IsEmpty) return mapped;
            var candidates = destination.Definitions.Values.ToLookup(style => style.Name);
            foreach (var style in source.Definitions.Values)
            {
                if (mapped.ContainsKey(style.Id)) continue;
                foreach (var candidate in candidates[style.Name])
                    if (Match(style.Id, candidate.Id)) break;
            }
            var missing = source.Definitions.Values.Where(style => !mapped.ContainsKey(style.Id)).ToArray();
            foreach (var style in missing) mapped.Add(style.Id, Allocate());
            foreach (var style in missing)
            {
                var id = mapped[style.Id];
                _definitions.Add(id, style with
                {
                    Id = id,
                    BasedOn = style.BasedOn is { } parent ? mapped[parent] : Base(style),
                    NextStyle = style.NextStyle is { } next ? mapped[next] : null,
                });
            }
            return mapped;

            RichStyleId? Base(RichStyleDefinition style) => style.Kind == RichStyleKind.Paragraph ? defaults : null;

            // Next-style links may be cyclic. Reuse the entire reachable graph
            // only when its formatting and both relationships agree.
            bool Match(RichStyleId original, RichStyleId existing)
            {
                var matches = new Dictionary<RichStyleId, RichStyleId>();
                var pending = new Stack<(RichStyleId Original, RichStyleId Existing)>();
                pending.Push((original, existing));
                while (pending.TryPop(out var pair))
                {
                    if (mapped.TryGetValue(pair.Original, out var known) || matches.TryGetValue(pair.Original, out known))
                    {
                        if (known != pair.Existing) return false;
                        continue;
                    }
                    var a = source.Definitions[pair.Original];
                    var b = destination.Definitions[pair.Existing];
                    if (a with { Id = b.Id, BasedOn = b.BasedOn, NextStyle = b.NextStyle } != b) return false;
                    if (a.BasedOn is { } parent && b.BasedOn is { } otherParent) pending.Push((parent, otherParent));
                    else if (a.BasedOn is not null || b.BasedOn != Base(a)) return false;
                    if (a.NextStyle is { } next && b.NextStyle is { } otherNext) pending.Push((next, otherNext));
                    else if (a.NextStyle != b.NextStyle) return false;
                    matches.Add(pair.Original, pair.Existing);
                }
                foreach (var pair in matches) mapped.Add(pair.Key, pair.Value);
                return true;
            }
        }

        internal RichStyleSheet Finish() => _definitions.Count == destination.Definitions.Count ? destination : new(_definitions.Values);
    }
}
