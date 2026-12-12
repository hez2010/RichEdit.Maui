using System.Text;
using RichEdit.Core.Rtf;
using Xunit;

namespace RichEdit.Core.Tests;

public sealed class RtfCodecTests
{
    [Theory]
    [InlineData(15)]
    [InlineData(0)]
    [InlineData(999)]
    public async Task CharacterStyleNextParagraphMetadataDoesNotInvalidateTheStyleSheet(int nextStyle)
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(
            @"{\rtf1{\stylesheet{\s0\snext1 Normal;}{\s1\sbasedon0\snext0\qc Heading;}" +
            $@"{{\*\cs15\snext{nextStyle}\b Emphasis;}}" +
            @"{\*\cs16\sbasedon15\i Strong;}}\pard\s1 title\par\pard\s0{\cs16 body}\par}"));
        var imported = await RtfCodec.ReadAsync(input, new() { RequireLossless = true }, TestContext.Current.CancellationToken);
        var snapshot = imported.Snapshot;
        Assert.Empty(imported.Diagnostics);
        Assert.Equal("title\nbody", snapshot.ProjectText().Text.ToString());
        Assert.Null(snapshot.Styles.Definitions[new(15)].NextStyle);
        Assert.Equal(new RichStyleId(15), snapshot.Styles.Definitions[new(16)].BasedOn);
        Assert.Equal(new RichStyleId(1), snapshot.Styles.Definitions[new(short.MaxValue)].NextStyle);
        Assert.Equal(new RichStyleId(short.MaxValue), snapshot.Styles.Definitions[new(1)].NextStyle);
        var body = Assert.Single(snapshot.Nodes.Values.OfType<RichText>(), run => run.Content.ToString() == "body");
        Assert.True(snapshot.ResolveCharacter(body.Id).Bold);
        Assert.True(snapshot.ResolveCharacter(body.Id).Italic);
        var restored = await RoundTrip(snapshot);
        Assert.Equal(snapshot.ProjectText().Text.ToString(), restored.ProjectText().Text.ToString());
        foreach (var style in snapshot.Styles.Definitions)
            Assert.Equal(style.Value, restored.Styles.Definitions[style.Key]);
    }

    [Fact]
    public async Task ImplicitNormalStyleCanBeTheBaseOfAnExplicitParagraphStyle()
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1{\stylesheet{\fs20\snext0 Normal;}{\s1\b\sbasedon0\snext0 Heading;}}\s1 title\par\s0 body\par}"));
        var result = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        var normal = Assert.Single(result.Snapshot.Styles.Definitions.Values, style => style.Name == "Normal");
        var heading = Assert.Single(result.Snapshot.Styles.Definitions.Values, style => style.Name == "Heading");
        Assert.Equal(normal.Id, heading.BasedOn);
        Assert.Equal(normal.Id, heading.NextStyle);
        Assert.Equal("title\nbody", result.Snapshot.ProjectText().Text.ToString());
        Assert.True(result.Snapshot.ResolveCharacter(Assert.Single(result.Snapshot.Nodes.Values.OfType<RichText>(), run => run.Content.ToString() == "title").Id).Bold);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task OriginalReferenceDocumentImportsItsStylesTablesAndContent()
    {
        using var input = typeof(RtfCodecTests).Assembly.GetManifestResourceStream("ReferenceDocument")!;
        var imported = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("It is an example test rtf-file", imported.Snapshot.ProjectText().Text.ToString());
        Assert.Contains(imported.Snapshot.Styles.Definitions.Values, style => style.Name == "Normal");
        Assert.Equal("Times New Roman", imported.Snapshot.DefaultCharacter.FontFamily.Value);
        Assert.NotEmpty(imported.Snapshot.Nodes.Values.OfType<RichTable>());
        var roman = imported.Snapshot.Nodes.Values.OfType<RichList>()
            .Where(list => list.Numbered && list.NumberStyle == RichListNumberingStyle.UpperRoman).OrderBy(list => list.Id.Value).ToArray();
        Assert.Equal(new[] { 1, 2, 3, 4 }, roman.Select(list => list.StartNumber));
        foreach (var alignment in new[] { "left", "right", "center" })
        {
            var run = Assert.Single(imported.Snapshot.Nodes.Values.OfType<RichText>(), run => run.Content.ToString().Contains($"reading is aligned {alignment}.", StringComparison.Ordinal));
            Assert.Equal(alignment == "right" ? 10d : 12d, imported.Snapshot.ResolveCharacter(run.Id).FontSize?.Points);
        }
        var restored = await RoundTrip(imported.Snapshot);
        Assert.Equal(imported.Snapshot.ProjectText().Text.ToString(), restored.ProjectText().Text.ToString());
    }

    [Fact]
    public async Task InterruptedListNumberingContinuesWithinItsOverrideAndNestedLevelsRestart()
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1{\*\listtable{\list{\listlevel\levelnfc0\levelstartat3}{\listlevel\levelnfc0\levelstartat1}\listid9}}{\*\listoverridetable{\listoverride\listid9\ls1}{\listoverride\listid9\ls2}}\pard\ls1 first\par\pard prose\par\pard\ls1 second\par\pard\ls1\ilvl1 child\par\pard gap\par\pard\ls1\ilvl1 child continued\par\pard\ls1 parent\par\pard\ls1\ilvl1 fresh child\par\pard\ls2 separate\par}"));
        var imported = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        var lists = imported.Snapshot.Nodes.Values.OfType<RichList>().OrderBy(list => list.Id.Value).ToArray();
        Assert.Equal(new[] { 3, 4, 1, 2, 5, 1, 3 }, lists.Select(list => list.StartNumber));
        var restored = await RoundTrip(imported.Snapshot);
        Assert.Equal(lists.Select(list => list.StartNumber), restored.Nodes.Values.OfType<RichList>().OrderBy(list => list.Id.Value).Select(list => list.StartNumber));
    }

    [Fact]
    public async Task DefaultFontAppliesBeforeAndAfterPlainAndParagraphStyleResets()
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1\deff7{\fonttbl{\f7 Times New Roman;}{\f8 Courier New;}}{\stylesheet{Normal;}{\s1\b\sbasedon0 Heading;}}body\par\f8 other\plain normal\par\s1 title\par}"));
        var imported = await RtfCodec.ReadAsync(input, new() { RequireLossless = true }, TestContext.Current.CancellationToken);
        foreach (var run in imported.Snapshot.Nodes.Values.OfType<RichText>())
            Assert.Equal(run.Content.ToString() == "other" ? "Courier New" : "Times New Roman", imported.Snapshot.ResolveCharacter(run.Id).FontFamily);
    }

    [Fact]
    public async Task TableRowsCanInheritDescriptorsIncludingAnEmptyFirstCell()
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1\trowd\cellx1000\cellx2000\intbl a\cell b\cell\row\pard\intbl\cell d\cell\row\pard tail\par}"));
        var imported = await RtfCodec.ReadAsync(input, new() { RequireLossless = true }, TestContext.Current.CancellationToken);
        var table = Assert.Single(imported.Snapshot.Nodes.Values.OfType<RichTable>());
        var grid = imported.Snapshot.GetTableGrid(table.Id);
        Assert.Equal(2, grid.Rows);
        Assert.Equal(2, grid.Columns);
        Assert.Equal("a\tb\n\td\ntail", imported.Snapshot.ProjectText().Text.ToString());
    }

    [Fact]
    public async Task NativeRtfTerminatorsAndZeroScalingAreHandledWithoutTruncatingContent()
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes("{\\rtf1\\charscalex0 text\\par}\r\n\0 \t"));
        var imported = await RtfCodec.ReadAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("text", imported.Snapshot.ProjectText().Text.ToString());
        Assert.Equal(100, imported.Snapshot.ResolveCharacter(Assert.Single(imported.Snapshot.Nodes.Values.OfType<RichText>()).Id).HorizontalScalePercent);
        Assert.Contains(imported.Diagnostics, diagnostic => diagnostic.Feature == "character-scale");
        stream.Position = 0;
        await Assert.ThrowsAsync<RtfFidelityException>(() => RtfCodec.ReadAsync(stream, new() { RequireLossless = true }, TestContext.Current.CancellationToken));
        using var invalid = new MemoryStream(Encoding.ASCII.GetBytes("{\\rtf1 text}\0unexpected"));
        await Assert.ThrowsAsync<FormatException>(() => RtfCodec.ReadAsync(invalid, cancellationToken: TestContext.Current.CancellationToken));
    }
    [Fact]
    public async Task NumberFormatsAndIndependentNestedRtfLevelsRemainSemanticLists()
    {
        foreach (var numberStyle in Enum.GetValues<RichListNumberingStyle>())
        {
            var snapshot = RichDocumentSnapshot.Build(edit =>
            {
                edit.ReplaceText(new(edit.Body, new(2), 0), 0, "one");
                edit.InsertParagraph(edit.Body, 1, "two");
                edit.WrapInList(edit.Body, 0, 2, true, 3, numberStyle);
            });
            var loaded = await RoundTrip(snapshot);
            var list = Assert.Single(loaded.Nodes.Values.OfType<RichList>());
            Assert.Equal(numberStyle, list.NumberStyle);
            Assert.Equal(3, list.StartNumber);
        }
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1{\*\listtable{\list{\listlevel\levelnfc1\levelstartat3}{\listlevel\levelnfc4\levelstartat2}\listid9}}{\*\listoverridetable{\listoverride\listid9\ls1}}\pard\ls1\ilvl0 outer\par\pard\ls1\ilvl1 inner\par\pard\ls1\ilvl0 next\par}"));
        var imported = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(imported.Diagnostics);
        var outer = imported.Snapshot.Get<RichList>(imported.Snapshot.Get<RichStory>(imported.Snapshot.Body).Blocks[0]);
        Assert.Equal(RichListNumberingStyle.UpperRoman, outer.NumberStyle);
        Assert.Equal(3, outer.StartNumber);
        Assert.Equal(2, outer.Items.Count);
        var inner = Assert.Single(imported.Snapshot.Nodes.Values.OfType<RichList>(), list => list.Id != outer.Id);
        Assert.Equal(RichListNumberingStyle.LowerLetter, inner.NumberStyle);
        Assert.Equal(2, inner.StartNumber);
    }

    [Fact]
    public async Task CharacterScaleUsesExactRtfPercentagesAndRetainsResetIntent()
    {
        var snapshot = RichDocumentSnapshot.Build(edit =>
        {
            edit.SetDefaultCharacterFormat(new() { HorizontalScalePercent = 125 });
            edit.ReplaceText(new(edit.Body, new(2), 0), 0, "wide normal narrow");
            edit.SetCharacterFormat(new(edit.Body, new(2), 5), 6, new() { HorizontalScalePercent = StyleValue<int>.Initial });
            edit.SetCharacterFormat(new(edit.Body, new(2), 12), 6, new() { HorizontalScalePercent = 83 });
        });
        var loaded = await RoundTrip(snapshot);
        Assert.Equal(snapshot.DefaultCharacter, loaded.DefaultCharacter);
        Assert.Equal(snapshot.Nodes.Values.OfType<RichText>().OrderBy(run => run.Content.ToString()).Select(run => run.Format),
            loaded.Nodes.Values.OfType<RichText>().OrderBy(run => run.Content.ToString()).Select(run => run.Format));
        Assert.Throws<ArgumentException>(() => RichDocumentSnapshot.Build(edit => edit.SetDefaultCharacterFormat(new() { HorizontalScalePercent = 0 })));
    }

    [Fact]
    public async Task VerticalPlacementHasOneCascadingModeAndExactHalfPointOffsets()
    {
        foreach (var position in new[] { RichVerticalPosition.Normal, RichVerticalPosition.Superscript, RichVerticalPosition.Subscript,
            RichVerticalPosition.Offset(7), RichVerticalPosition.Offset(-13) })
        {
            var snapshot = RichDocumentSnapshot.Build(edit =>
            {
                edit.ReplaceText(new(edit.Body, new(2), 0), 0, "placed");
                edit.SetCharacterFormat(new(edit.Body, new(2), 0), 6, new() { VerticalPosition = position });
            });
            var loaded = await RoundTrip(snapshot);
            Assert.Equal(position, loaded.ResolveCharacter(Assert.Single(loaded.Nodes.Values.OfType<RichText>()).Id).VerticalPosition);
        }
        var style = new RichCharacterStyle { Script = RichScript.Superscript, VerticalPosition = RichVerticalPosition.Offset(3) };
        Assert.Equal(RichScript.Normal, style.Script.Value);
        Assert.Equal(RichVerticalPosition.Superscript, (style with { Script = RichScript.Superscript }).VerticalPosition.Value);
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1\up raised\par}"));
        var imported = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(RichVerticalPosition.Offset(6), imported.Snapshot.ResolveCharacter(Assert.Single(imported.Snapshot.Nodes.Values.OfType<RichText>()).Id).VerticalPosition);
    }

    [Theory]
    [InlineData(@"{\rtf1 aaa\qc bbb\par}", RichAlignment.Center)]
    [InlineData(@"{\rtf1 aaa{\qc bbb}ccc\par}", RichAlignment.Left)]
    [InlineData(@"{\rtf1 aaa{\qc bbb}\par}", RichAlignment.Left)]
    [InlineData(@"{\rtf1{\qc aaa}}", RichAlignment.Left)]
    [InlineData(@"{\rtf1\qc aaa}", RichAlignment.Left)]
    [InlineData(@"{\rtf1{\qc aaa\par}}", RichAlignment.Center)]
    public async Task ExternalParagraphPropertiesAreCapturedAtTheParagraphMark(string rtf, RichAlignment alignment)
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(rtf));
        var imported = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        var paragraph = imported.Snapshot.Get<RichStory>(imported.Snapshot.Body).Blocks[0];
        Assert.Equal(alignment, imported.Snapshot.ResolveParagraph(paragraph).Alignment);
    }

    [Fact]
    public async Task EveryUnderlineAndDistributedAlignmentRoundTripsWithoutApproximation()
    {
        foreach (var underline in Enum.GetValues<RichUnderline>())
        {
            var snapshot = RichDocumentSnapshot.Build(edit =>
            {
                edit.ReplaceText(new(edit.Body, new(2), 0), 0, "underlined words");
                edit.SetCharacterFormat(new(edit.Body, new(2), 0), 16, new() { Underline = underline });
                edit.SetParagraphFormat(new(2), new() { Alignment = RichAlignment.Distributed });
            });
            var result = await RoundTrip(snapshot);
            Assert.Equal(underline, result.ResolveCharacter(Assert.Single(result.Nodes.Values.OfType<RichText>()).Id).Underline);
            Assert.Equal(RichAlignment.Distributed, result.ResolveParagraph(result.Get<RichStory>(result.Body).Blocks[0]).Alignment);
        }
    }

    [Fact]
    public async Task LineSpacingRetainsAbsoluteMultipleAndCascadeIntent()
    {
        foreach (var spacing in new[] { RichLineSpacing.Automatic, RichLineSpacing.Multiple(1), RichLineSpacing.Multiple(1.5),
            RichLineSpacing.Multiple(2), RichLineSpacing.Multiple(1.2), RichLineSpacing.AtLeast(new(271)), RichLineSpacing.Exactly(new(319)) })
        {
            var snapshot = RichDocumentSnapshot.Build(edit =>
            {
                edit.SetDefaultParagraphFormat(new() { LineSpacing = RichLineSpacing.Multiple(2) });
                edit.SetParagraphFormat(new(2), new() { LineSpacing = spacing });
            });
            var loaded = await RoundTrip(snapshot);
            Assert.Equal(snapshot.DefaultParagraph, loaded.DefaultParagraph);
            Assert.Equal(spacing, loaded.ResolveParagraph(loaded.Get<RichStory>(loaded.Body).Blocks[0]).LineSpacing);
        }
        var reset = RichDocumentSnapshot.Build(edit => edit.SetParagraphFormat(new(2), new() { LineSpacing = StyleValue<RichLineSpacing>.Initial }));
        var restored = await RoundTrip(reset);
        Assert.Equal(StyleValueKind.Initial, restored.Get<RichParagraph>(restored.Get<RichStory>(restored.Body).Blocks[0]).Format.LineSpacing.Kind);
        using var legacy = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1{\*\remodel1}\pard{\*\rep\reinherit4095\reinitial0\renull0}old}"));
        var old = await RtfCodec.ReadAsync(legacy, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(StyleValueKind.Inherit, old.Snapshot.Get<RichParagraph>(old.Snapshot.Get<RichStory>(old.Snapshot.Body).Blocks[0]).Format.LineSpacing.Kind);
        Assert.Empty(old.Diagnostics);
        using var external = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1\pard\slmult1\sl288 text\par}"));
        var imported = await RtfCodec.ReadAsync(external, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(RichLineSpacing.Multiple(1.2), imported.Snapshot.ResolveParagraph(imported.Snapshot.Get<RichStory>(imported.Snapshot.Body).Blocks[0]).LineSpacing);
    }

    [Fact]
    public async Task TabStopsLeadersHyphenationAndExplicitClearingRoundTrip()
    {
        var stops = new RichTabStops(Enum.GetValues<RichTabLeader>().Select((leader, index) =>
            new RichTabStop(new(720 + index * 480), (RichTabAlignment)(index % 4), leader)));
        Assert.Equal(stops, new RichTabStops(stops.Reverse()));
        Assert.Equal(stops.GetHashCode(), new RichTabStops(stops.Reverse()).GetHashCode());
        var snapshot = RichDocumentSnapshot.Build(edit =>
        {
            edit.SetDefaultParagraphFormat(new() { TabStops = stops, Hyphenation = true });
            edit.SetParagraphFormat(new(2), new() { TabStops = RichTabStops.Empty, Hyphenation = StyleValue<bool>.Initial });
            var second = edit.InsertParagraph(edit.Body, 1, "a\tb");
            edit.SetParagraphFormat(second, new() { TabStops = stops, Hyphenation = true });
        });
        var loaded = await RoundTrip(snapshot);
        Assert.Equal(snapshot.DefaultParagraph, loaded.DefaultParagraph);
        var paragraphs = loaded.Get<RichStory>(loaded.Body).Blocks;
        Assert.Empty(loaded.ResolveParagraph(paragraphs[0]).TabStops);
        Assert.False(loaded.ResolveParagraph(paragraphs[0]).Hyphenation);
        Assert.Equal(stops, loaded.ResolveParagraph(paragraphs[1]).TabStops);
        Assert.True(loaded.ResolveParagraph(paragraphs[1]).Hyphenation);
        using var external = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1\pard\tqr\tldot\tx1440\tqc\tx720\tql\tx720 a\tab b\par}"));
        var imported = await RtfCodec.ReadAsync(external, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(imported.Diagnostics);
        var importedStops = imported.Snapshot.ResolveParagraph(imported.Snapshot.Get<RichStory>(imported.Snapshot.Body).Blocks[0]).TabStops.ToArray();
        Assert.Equal(new RichTabStop(new(720)), importedStops[0]);
        Assert.Equal(new RichTabStop(new(1440), RichTabAlignment.Right, RichTabLeader.Dots), importedStops[1]);
        Assert.Throws<ArgumentException>(() => new RichTabStops([new(new(100)), new(new(100))]));
        Assert.Throws<ArgumentException>(() => RichDocumentSnapshot.Build(edit => edit.SetParagraphFormat(new(2), new() { TabStops = StyleValue<RichTabStops>.FromValue(null!) })));
    }

    [Fact]
    public async Task CharacterAndParagraphShadingPreserveCoverageColorsAndIndependentBackgrounds()
    {
        foreach (var amount in new[] { 0, 3333, 10000 })
        {
            var shading = new RichShading(amount, new(200, 30, 20), new(40, 50, 210));
            var character = new RichCharacterStyle { Shading = shading, Background = new RichColor(1, 200, 30) };
            var paragraph = new RichParagraphStyle { Shading = shading, Background = new RichColor(220, 230, 30) };
            var snapshot = RichDocumentSnapshot.Build(edit =>
            {
                edit.SetDefaultCharacterFormat(character);
                edit.SetDefaultParagraphFormat(paragraph);
                edit.SetStyles(new([new(new(1), "Shaded", RichStyleKind.Paragraph) { Character = character, Paragraph = paragraph }]));
                edit.ReplaceText(new(edit.Body, new(2), 0), 0, "shaded");
                edit.SetParagraphStyle(new(2), new(1));
                edit.SetParagraphFormat(new(2), paragraph);
                edit.SetCharacterFormat(new(edit.Body, new(2), 0), 6, character);
            });
            var result = await RoundTrip(snapshot);
            Assert.Equal(character, result.DefaultCharacter);
            Assert.Equal(paragraph, result.DefaultParagraph);
            Assert.Equal(snapshot.Styles.Definitions[new(1)], result.Styles.Definitions[new(1)]);
            Assert.Equal(character, Assert.Single(result.Nodes.Values.OfType<RichText>()).Format);
            Assert.Equal(paragraph, Assert.Single(result.Nodes.Values.OfType<RichParagraph>()).Format);
        }
        var cleared = RichDocumentSnapshot.Build(edit =>
        {
            edit.ReplaceText(new(edit.Body, new(2), 0), 0, "reset");
            edit.SetCharacterFormat(new(edit.Body, new(2), 0), 5, new() { Shading = StyleValue<RichShading?>.Initial });
            edit.SetParagraphFormat(new(2), new() { Shading = StyleValue<RichShading?>.FromValue(null) });
        });
        var restored = await RoundTrip(cleared);
        Assert.Equal(StyleValueKind.Initial, Assert.Single(restored.Nodes.Values.OfType<RichText>()).Format.Shading.Kind);
        Assert.Equal(StyleValue<RichShading?>.FromValue(null), Assert.Single(restored.Nodes.Values.OfType<RichParagraph>()).Format.Shading);
    }

    [Fact]
    public async Task ParagraphBordersRoundTripAndMixedSideImportsReportTheirApproximation()
    {
        foreach (var style in Enum.GetValues<RichBorderStyle>())
        {
            var border = new RichBorder(RichBorderSides.All, style, new(37), new(14, 81, 212));
            var snapshot = RichDocumentSnapshot.Build(edit =>
            {
                edit.SetDefaultParagraphFormat(new() { Border = border });
                edit.SetParagraphFormat(new(2), new() { Border = border with { Sides = RichBorderSides.Left | RichBorderSides.Bottom } });
                var clear = edit.InsertParagraph(edit.Body, 1, "clear");
                edit.SetParagraphFormat(clear, new() { Border = StyleValue<RichBorder?>.FromValue(null) });
            });
            var loaded = await RoundTrip(snapshot);
            Assert.Equal(snapshot.DefaultParagraph, loaded.DefaultParagraph);
            var paragraphs = loaded.Get<RichStory>(loaded.Body).Blocks;
            Assert.Equal(border with { Sides = RichBorderSides.Left | RichBorderSides.Bottom }, loaded.ResolveParagraph(paragraphs[0]).Border);
            Assert.Null(loaded.ResolveParagraph(paragraphs[1]).Border);
        }
        using var external = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1\pard\brdrl\brdrs\brdrw20\brdrr\brdrdb\brdrw30 mixed\par}"));
        var imported = await RtfCodec.ReadAsync(external, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(imported.Diagnostics, item => item.Feature == "paragraph-border-sides");
        external.Position = 0;
        await Assert.ThrowsAsync<RtfFidelityException>(() => RtfCodec.ReadAsync(external, new() { RequireLossless = true }, TestContext.Current.CancellationToken));
        using var styled = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1{\stylesheet{\s1\brdrl\brdrs\brdrw20 Left;}}\pard\s1\brdrr\brdrs\brdrw20 text\par}"));
        var inherited = await RtfCodec.ReadAsync(styled, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(inherited.Diagnostics);
        Assert.Equal(RichBorderSides.Left | RichBorderSides.Right,
            inherited.Snapshot.ResolveParagraph(inherited.Snapshot.Get<RichStory>(inherited.Snapshot.Body).Blocks[0]).Border!.Sides);
        Assert.Throws<ArgumentException>(() => RichDocumentSnapshot.Build(edit => edit.SetParagraphFormat(new(2), new()
        { Border = new RichBorder(RichBorderSides.All, RichBorderStyle.Single, new(256)) })));
    }

    [Theory]
    [InlineData("")]
    [InlineData("one\ntwo\n")]
    [InlineData("a{b}\\c\t日本語😀\u2028e\uFFFC")]
    public async Task PlainContentRoundTripsAsSemanticParagraphs(string text)
    {
        var snapshot = RichDocumentSnapshot.FromPlainText(text);
        var loaded = await RoundTrip(snapshot);
        Assert.Equal(text, loaded.ProjectText().Text.ToString());
        Assert.Equal(snapshot.Nodes.Values.OfType<RichParagraph>().Count(), loaded.Nodes.Values.OfType<RichParagraph>().Count());
        Assert.All(loaded.Nodes.Values.OfType<RichInline>(), inline => Assert.Equal(new RichCharacterStyle(), inline.Format));
    }

    [Fact]
    public async Task StylesDefaultsAndAllCascadeOperationsRoundTrip()
    {
        var character = new RichCharacterStyle
        {
            FontFamily = "Example; Family", FontSize = new RichFontSize(29), Bold = false,
            Italic = StyleValue<bool>.Initial, Underline = RichUnderline.Wave, UnderlineColor = new RichColor(2, 3, 4),
            Foreground = StyleValue<RichColor?>.FromValue(null), Background = new RichColor(11, 12, 13), Strike = RichStrike.Double,
            Script = RichScript.Superscript, CharacterSpacing = new RichLength(17), SmallCaps = true,
            AllCaps = false, Shadow = true, Outline = false, Hidden = true, Language = "ja-JP", Direction = RichDirection.RightToLeft,
        };
        var paragraph = new RichParagraphStyle { Alignment = RichAlignment.Justify, Direction = RichDirection.LeftToRight,
            LeadingIndent = new RichLength(121), TrailingIndent = new RichLength(80), FirstLineIndent = new RichLength(-20),
            SpaceBefore = new RichLength(24), SpaceAfter = new RichLength(30), HeadingLevel = 3, KeepTogether = true,
            KeepWithNext = StyleValue<bool>.Initial, WidowControl = false, Background = new RichColor(42, 43, 44) };
        var snapshot = RichDocumentSnapshot.Build(edit =>
        {
            edit.SetDefaultCharacterFormat(new() { FontFamily = "Default", FontSize = new RichFontSize(24) });
            edit.SetDefaultParagraphFormat(new() { SpaceAfter = new RichLength(60) });
            edit.SetStyles(new([
                new(new(1), "Body; name", RichStyleKind.Paragraph) { Character = new() { Bold = true }, Paragraph = new() { Alignment = RichAlignment.Center }, NextStyle = new(1) },
                new(new(2), "Child", RichStyleKind.Paragraph) { BasedOn = new(1), Character = character, Paragraph = paragraph },
            ]));
            edit.SetParagraphStyle(new(2), new(2));
            edit.ReplaceText(new(edit.Body, new(2), 0), 0, "styled");
            edit.SetCharacterFormat(new(edit.Body, new(2), 0), 6, character);
            edit.SetParagraphFormat(new(2), paragraph);
        });
        var loaded = await RoundTrip(snapshot);
        Assert.Equal(snapshot.DefaultCharacter, loaded.DefaultCharacter);
        Assert.Equal(snapshot.DefaultParagraph, loaded.DefaultParagraph);
        foreach (var style in snapshot.Styles.Definitions) Assert.Equal(style.Value, loaded.Styles.Definitions[style.Key]);
        Assert.Equal(character, Assert.Single(loaded.Nodes.Values.OfType<RichText>()).Format);
        Assert.Equal(paragraph, Assert.Single(loaded.Nodes.Values.OfType<RichParagraph>()).Format);
    }

    [Fact]
    public async Task NestedMergedTablesAndListsRetainStructure()
    {
        var snapshot = RichDocumentSnapshot.Build(edit =>
        {
            var table = edit.InsertTable(edit.Body, 1, 3, [new(1000), new(2000), new(1400)]);
            var initial = edit.Snapshot;
            var cell = initial.GetTableGrid(table)[0, 0];
            var paragraph = initial.Get<RichTableCell>(cell).Blocks[0];
            edit.ReplaceText(new(edit.Body, paragraph, 0), 0, "merged");
            edit.MergeCells(new(table, 0, 0, 2, 2));
            edit.InsertTable(cell, 1, 2, [new(700)]);
            var list = edit.WrapInList(edit.Body, 0, 2, true, 4);
            var item = edit.Snapshot.Get<RichList>(list).Items[0];
            edit.InsertParagraph(item, 1, "continuation");
        });
        var loaded = await RoundTrip(snapshot);
        Assert.Equal(Shape(snapshot), Shape(loaded));
        Assert.Equal(snapshot.ProjectText().Text.ToString(), loaded.ProjectText().Text.ToString());
    }

    [Fact]
    public async Task AdjacentTablesRetainSeparateIdentitiesWithoutAuthoringSpacerParagraphs()
    {
        var snapshot = RichDocumentSnapshot.Build(edit =>
        {
            var outer = edit.InsertTable(edit.Body, 1, 1, [new(3000)]);
            var cell = edit.Snapshot.GetTableGrid(outer)[0, 0];
            edit.InsertTable(cell, 1, 1, [new(1000)]);
            edit.InsertTable(cell, 2, 1, [new(500), new(800)]);
            edit.InsertTable(edit.Body, 2, 2, [new(700), new(900)]);
            edit.DeleteBlock(new(2));
        });
        var loaded = await RoundTrip(snapshot);
        Assert.Equal(Shape(snapshot), Shape(loaded));
    }

    [Fact]
    public async Task ImagesResourcesAnnotationsAndOrphansRoundTrip()
    {
        var document = new RichDocument(RichDocumentSnapshot.FromPlainText("abcdef\nsecond"));
        document.Edit(edit =>
        {
            var paragraph = new RichNodeId(2);
            var range = new RichTextSelection(new(edit.Body, paragraph, 4, TextEdit.Core.CaretAffinity.Upstream), new(edit.Body, paragraph, 1));
            edit.AddBookmark("Selection", range);
            edit.AddComment(range, "a\r\nb\nc\rd😀", "Author", new DateTimeOffset(2026, 10, 11, 3, 25, 0, TimeSpan.Zero));
            var orphan = edit.AddComment(new(new(edit.Body, paragraph, 0), new(edit.Body, paragraph, 1)), "keep");
            edit.ReplaceText(new(edit.Body, paragraph, 0), 1, "X");
            var asset = edit.AddImageAsset(RichImageKind.Png, new byte[] { 1, 2, 3, 4 });
            edit.InsertImage(new(edit.Body, paragraph, 6), asset, new(100), new(200), "Alt😀");
            edit.InsertImage(new(edit.Body, paragraph, 7), asset, new(300), new(400), "");
            edit.AddImageAsset(RichImageKind.Jpeg, new byte[] { 6, 7, 8 });
        });
        var snapshot = document.CurrentSnapshot;
        var loaded = await RoundTrip(snapshot);
        Assert.Equal(snapshot.ProjectText().Text.ToString(), loaded.ProjectText().Text.ToString());
        Assert.Equal(2, loaded.Assets.Count);
        var images = loaded.Nodes.Values.OfType<RichImage>().OrderBy(image => image.Width.Twips).ToArray();
        Assert.Equal(images[0].Asset, images[1].Asset);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, loaded.Assets[images[0].Asset].Data);
        Assert.Equal("Alt😀", images[0].AlternativeText);
        Assert.Equal("", images[1].AlternativeText);
        Assert.Equal(2, loaded.Comments.Count);
        var comment = Assert.Single(loaded.Comments.Values, comment => !comment.IsOrphaned);
        Assert.Equal("a\r\nb\nc\rd😀", comment.Text);
        Assert.Equal("Author", comment.Author);
        Assert.Equal(new DateTimeOffset(2026, 10, 11, 3, 25, 0, TimeSpan.Zero), comment.Created);
        Assert.Equal(4, comment.Range!.Anchor.Offset);
        Assert.Equal(1, comment.Range.Active.Offset);
        Assert.Equal(TextEdit.Core.CaretAffinity.Upstream, comment.Range.Anchor.Affinity);
        Assert.Equal("Selection", Assert.Single(loaded.Bookmarks.Values).Name);
    }

    [Fact]
    public async Task ExternalRtfDecodesDbcsAndReportsUnsupportedDestinations()
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1\ansi\ansicpg932 A\'82\'a0\u12354?{\*\unknown hidden}{\b B}{\pict\pngblip\picwgoal20\pichgoal20 0102}}"));
        var result = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("AああB\uFFFC", result.Snapshot.ProjectText().Text.ToString());
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Feature == "unknown");
        input.Position = 0;
        await Assert.ThrowsAsync<RtfFidelityException>(() => RtfCodec.ReadAsync(input, new() { RequireLossless = true }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnsupportedHyperlinkBehaviorRetainsTheInstructionAndReportsItsEditingLimit()
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1{\field{\*\fldinst HYPERLINK ""https://example.test"" \\t ""frame""}{\fldrslt result}}}"));
        var result = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        var field = Assert.Single(result.Snapshot.Nodes.Values.OfType<RichField>());
        Assert.Contains("frame", field.Instruction);
        Assert.Equal("result", field.Result);
        Assert.Contains(result.Diagnostics, value => value.Feature == "hyperlink-options");
        var loaded = await RoundTrip(result.Snapshot);
        Assert.Equal(field.Instruction, Assert.Single(loaded.Nodes.Values.OfType<RichField>()).Instruction);
    }

    [Fact]
    public async Task LimitsCancellationAndStreamOwnershipAreEnforced()
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1 abcdef}"));
        await Assert.ThrowsAsync<FormatException>(() => RtfCodec.ReadAsync(input, new() { MaximumTextLength = 3 }, TestContext.Current.CancellationToken));
        Assert.True(input.CanRead);
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RtfCodec.WriteAsync(RichDocumentSnapshot.Empty, output, new(true)));
        Assert.Equal(0, output.Length);
        Assert.True(output.CanWrite);
    }

    [Fact]
    public async Task ResourceBudgetIncludesUnreferencedDefinitionsPendingAnchorsAndDiagnostics()
    {
        var entries = Enumerable.Range(1, 20);
        string Join(Func<int, string> entry) => string.Concat(entries.Select(entry));
        var payloads = new[]
        {
            @"{\fonttbl" + Join(index => $@"{{\f{index} Font{index};}}") + "}",
            @"{\colortbl;" + Join(index => $@"\red{index};") + "}",
            @"{\stylesheet" + Join(index => $@"{{\s{index} Style{index};}}") + "}",
            @"{\*\listtable" + Join(index => $@"{{\list\listid{index}}}") + "}",
            @"{\*\listoverridetable" + Join(index => $@"{{\listoverride\listid{index}\ls{index}}}") + "}",
            Join(index => $@"{{\*\bkmkstart bookmark{index}}}"),
            Join(index => $@"\unknown{(char)('a' + index)} "),
        };
        foreach (var payload in payloads)
        {
            using var input = new MemoryStream(Encoding.ASCII.GetBytes(@"{\rtf1" + payload + " x}"));
            var error = await Assert.ThrowsAsync<FormatException>(() => RtfCodec.ReadAsync(input, new() { MaximumNodes = 8 }, TestContext.Current.CancellationToken));
            Assert.Contains("node/resource limit", error.Message);
            Assert.True(input.CanRead);
        }
    }

    [Fact]
    public async Task StreamingDecoderRetainsDbcsPairsAcrossBufferBoundaries()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var expected = "a" + new string('あ', 10_000);
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes(@"{\rtf1\ansi\ansicpg932 "));
        stream.Write(Encoding.GetEncoding(932).GetBytes(expected));
        stream.WriteByte((byte)'}');
        stream.Position = 0;
        var result = await RtfCodec.ReadAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(expected, result.Snapshot.ProjectText().Text.ToString());
    }

    [Fact]
    public async Task LinksFieldsAndCharacterStylesRetainAuthoredSemantics()
    {
        var snapshot = RichDocumentSnapshot.Build(edit =>
        {
            edit.SetStyles(new([new(new(5), "Link style", RichStyleKind.Character) { Character = new() { Underline = RichUnderline.Single } }]));
            edit.ReplaceText(new(edit.Body, new(2), 0), 0, "one two");
            edit.SetHyperlink(new(edit.Body, new(2), 0), 3, new("https://example.test/a?x=\"q\"&y=\\", "Open \"page\""));
            edit.SetCharacterStyle(new(edit.Body, new(2), 0), 3, new(5));
            edit.SetParagraphCharacterFormat(new(2), new() { Italic = true });
            var field = edit.InsertField(new(edit.Body, new(2), 7), " DATE \\@ \"yyyy-MM-dd\" ", "2026-10-11");
            edit.SetFieldResult(field, "2026-10-12");
            edit.SetHyperlink(new(edit.Body, new(2), 7), 1, null);
            edit.InsertField(new(edit.Body, new(2), 8), "HYPERLINK \"#bookmark\"", "");
        });
        var loaded = await RoundTrip(snapshot);
        Assert.Equal("one two\uFFFC\uFFFC", loaded.ProjectText().Text.ToString());
        var link = Assert.Single(loaded.Nodes.Values.OfType<RichText>(), run => run.Link is not null);
        Assert.Equal("one", link.Content.ToString());
        Assert.Equal(new RichStyleId(5), link.Style);
        Assert.Equal("https://example.test/a?x=\"q\"&y=\\", link.Link!.Target);
        Assert.Equal("Open \"page\"", link.Link.ToolTip);
        Assert.Equal(new RichCharacterStyle { Italic = true }, Assert.Single(loaded.Nodes.Values.OfType<RichParagraph>()).Character);
        var fields = loaded.Nodes.Values.OfType<RichField>().OrderBy(field => field.Id.Value).ToArray();
        Assert.Equal(2, fields.Length);
        Assert.Equal(" DATE \\@ \"yyyy-MM-dd\" ", fields[0].Instruction);
        Assert.Equal("2026-10-12", fields[0].Result);
        Assert.Equal("HYPERLINK \"#bookmark\"", fields[1].Instruction);
        Assert.Equal("", fields[1].Result);
    }

    [Fact]
    public async Task ExternalListsAndTablesImportAsStructure()
    {
        const string rtf = @"{\rtf1\ansi{\*\listtable{\list{\listlevel\levelnfc0\levelstartat3}\listid1}}{\*\listoverridetable{\listoverride\listid1\ls1}}
\pard\ls1 first\par\pard\ls1 second\par\pard tail\par
\trowd\cellx1000\cellx2000\intbl A\cell B\cell\row
\trowd\cellx1000\cellx2000\intbl C\cell D\cell\row}";
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(rtf));
        var result = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(result.Diagnostics);
        var list = Assert.Single(result.Snapshot.Nodes.Values.OfType<RichList>());
        Assert.True(list.Numbered);
        Assert.Equal(3, list.StartNumber);
        Assert.Equal(2, list.Items.Count);
        var table = Assert.Single(result.Snapshot.Nodes.Values.OfType<RichTable>());
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal("first\nsecond\ntail\nA\tB\nC\tD", result.Snapshot.ProjectText().Text.ToString());
    }

    private static async Task<RichDocumentSnapshot> RoundTrip(RichDocumentSnapshot snapshot)
    {
        using var output = new MemoryStream();
        await RtfCodec.WriteAsync(snapshot, output, TestContext.Current.CancellationToken);
        output.Position = 0;
        var result = await RtfCodec.ReadAsync(output, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(result.Diagnostics);
        return result.Snapshot;
    }

    private static string Shape(RichDocumentSnapshot snapshot)
    {
        return Visit(snapshot.Body);
        string Visit(RichNodeId id)
        {
            var node = snapshot.Get<RichNode>(id);
            var detail = node switch
            {
                RichText text => text.Content.ToString(),
                RichTable table => string.Join(',', table.Columns.Select(width => width.Twips)),
                RichTableCell cell => $"{cell.Column},{cell.ColumnSpan},{cell.RowSpan}",
                RichList list => $"{list.Numbered},{list.StartNumber}",
                _ => "",
            };
            return $"{node.GetType().Name}({detail})[" + string.Join('|', RichDocumentSnapshot.Children(node).Select(Visit)) + "]";
        }
    }

    [Fact]
    public async Task ListsAndTablesKeepTheirOwnFollowingBlocks()
    {
        var source = RichDocumentSnapshot.Build(edit =>
        {
            var list = edit.WrapInList(edit.Body, 0, 1);
            var item = edit.Snapshot.Get<RichList>(list).Items.Single();
            edit.InsertTable(item, 1, 1, [new(1000)]);
            edit.InsertParagraph(edit.Body, 1, "outside");
            edit.InsertTable(edit.Body, 0, 1, [new(1200)]);
        });
        Assert.Equal(Shape(source), Shape(await RoundTrip(source)));
    }

    [Fact]
    public async Task CommentPicturesStayOutOfBodyText()
    {
        const string rtf = @"{\rtf1 a{\*\annotation note{\pict\pngblip\picwgoal20\pichgoal20 01}end}b}";
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(rtf));
        var result = await RtfCodec.ReadAsync(input, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("ab", result.Snapshot.ProjectText().Text.ToString());
        Assert.Equal("note\uFFFCend", Assert.Single(result.Snapshot.Comments.Values).Text);
        Assert.NotEmpty(result.Diagnostics);
    }

    [Fact]
    public async Task AuthoredNamesKeepSurroundingWhitespace()
    {
        var source = RichDocumentSnapshot.Build(edit =>
        {
            edit.SetStyles(new([new(new(1), " Title ", RichStyleKind.Paragraph)]));
            edit.SetDefaultCharacterFormat(new() { FontFamily = " Font " });
        });
        var loaded = await RoundTrip(source);
        Assert.Equal(" Title ", Assert.Single(loaded.Styles.Definitions.Values).Name);
        Assert.Equal(" Font ", loaded.DefaultCharacter.FontFamily.Value);
    }

    [Fact]
    public async Task LongUnicodeRunsKeepInlineBoundariesAndAnnotations()
    {
        var text = new string('漢', 4099);
        var source = RichDocumentSnapshot.Build(edit =>
        {
            var start = new RichTextPoint(edit.Body, new(2), 0);
            edit.ReplaceText(start, 0, text);
            edit.SetCharacterFormat(start, 2001, new() { Bold = true });
            edit.InsertField(start with { Offset = 3000 }, "REF ref", "value");
            edit.AddBookmark("ref", new(start, start with { Offset = 2999 }));
        });
        var result = await RoundTrip(source);
        Assert.Equal(Shape(source), Shape(result));
        Assert.Equal(2999, Assert.Single(result.Bookmarks.Values).Range!.Active.Offset);
    }
}
