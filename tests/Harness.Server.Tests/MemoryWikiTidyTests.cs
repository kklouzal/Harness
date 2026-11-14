using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryWikiTidyTests
{
    [Fact]
    public void ARepeatedSectionMergesIntoItsFirstOccurrenceAndDropsVerbatimRepeatedItems()
    {
        const string page = """
            # Game

            ## The Manifold (Research System)
            - Research costs Insight per tier.
            - Nodes unlock in order.

            ## Combat
            Combat is turn based in every encounter.

            ##   the manifold  (research system) ##
            -   Research costs   Insight per tier.
            - A new node: Resonance Lattice.
            """;
        Assert.Equal("""
            # Game

            ## The Manifold (Research System)
            - Research costs Insight per tier.
            - Nodes unlock in order.

            - A new node: Resonance Lattice.

            ## Combat
            Combat is turn based in every encounter.
            """, MemoryWikiTidy.Tidy(page));
    }

    [Fact]
    public void TheSameUnitUnderDifferentSectionsIsKeptAndRepeatsAreDroppedOnlyWithinASection()
    {
        const string page = """
            ## Feature A
            Status: pending owner review.

            ## Feature B
            Status: pending owner review.

            ## Feature A
            Status: pending owner review.

            A paragraph repeated in a merged section.

            A paragraph repeated in a merged section.
            """;
        Assert.Equal("""
            ## Feature A
            Status: pending owner review.

            A paragraph repeated in a merged section.

            ## Feature B
            Status: pending owner review.
            """, MemoryWikiTidy.Tidy(page));
    }

    [Fact]
    public void SubsectionsMergeUnderTheirParentAndContentBeforeTheFirstHeadingIsItsOwnSection()
    {
        const string page = """
            Preamble that introduces the page.

            ## Alpha
            Alpha fact number one.

            ### Detail
            Detail fact number one.

            ## Beta
            Beta fact number one.

            Preamble that introduces the page.

            ## Alpha
            ### Detail
            Detail fact number two.

            ### Extra
            Extra fact number one.
            """;
        // A new subsection of a merged section stays under it, not after the later sibling.
        Assert.Equal("""
            Preamble that introduces the page.

            ## Alpha
            Alpha fact number one.

            ### Detail
            Detail fact number one.

            Detail fact number two.

            ### Extra
            Extra fact number one.

            ## Beta
            Beta fact number one.

            Preamble that introduces the page.
            """, MemoryWikiTidy.Tidy(page));
    }

    [Fact]
    public void CodeTablesAndNestedItemContentAreKeptWholeAndShortUnitsAndBreaksAreNeverDropped()
    {
        const string code = "```text\n- Research costs Insight per tier.\n- Research costs Insight per tier.\n```";
        const string table = "| Key | Value |\n| --- | --- |\n| tier | Research costs Insight |\n| tier | Research costs Insight |";
        var page = "## Notes\n" + code + "\n\n" + table + "\n\n"
            + "- Item with nested detail here.\n  - nested child one\n  - nested child one\n- Done: yes\n- Done: yes\n\n---\n\n---\n\n"
            + "## Notes\n- Item with nested detail here.\n  - nested child two\n\n" + code + "\n\n" + table + "\n";
        Assert.Equal("## Notes\n" + code + "\n\n" + table + "\n\n"
            + "- Item with nested detail here.\n  - nested child one\n  - nested child one\n- Done: yes\n- Done: yes\n\n---\n\n---\n\n"
            + "- Item with nested detail here.\n  - nested child two\n", MemoryWikiTidy.Tidy(page));
    }

    [Fact]
    public void ACleanPageIsReturnedByteForByteAndTidyIsIdempotent()
    {
        const string clean = "  # Title\r\n\r\nIntro.\n## A\n- one item here\n- two item here\n\n\n## B\nC# is a language.\n## C#\nText.";
        Assert.Same(clean, MemoryWikiTidy.Tidy(clean));
        // Merging can join a skipped-level subsection after a subsection of another level; the
        // result is parsed again, so a second tidy finds nothing to change.
        const string skipped = "## A\n### X\n#### Y\ny one is here.\n## B\nb one is here.\n## A\n#### Y\ny two is here.\n";
        var tidied = MemoryWikiTidy.Tidy(skipped);
        Assert.Same(tidied, MemoryWikiTidy.Tidy(tidied));
        Assert.Contains("y one is here.", tidied);
        Assert.Contains("y two is here.", tidied);
        Assert.Contains("b one is here.", tidied);
    }
}
