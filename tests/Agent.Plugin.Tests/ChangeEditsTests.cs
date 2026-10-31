using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>A change's edit goes whole when it fits, and as its changed region with its line numbers when it does not.</summary>
public class ChangeEditsTests
{
    [Fact]
    public void An_edit_that_fits_goes_whole_from_line_one()
    {
        var edit = ChangeEdits.Fit(new ChangeEdit { Path = "a.ini", Before = "x=1\ny=2", After = "x=1\ny=3" });

        edit.Before.Should().Be("x=1\ny=2");
        edit.After.Should().Be("x=1\ny=3");
        edit.StartLine.Should().BeNull();
    }

    [Fact]
    public void A_text_too_long_is_cut_to_its_changed_region_with_three_lines_around_it_and_its_first_line_number()
    {
        var lines = Enumerable.Range(1, 40_000).Select(i => $"line{i}=value").ToArray();
        var before = string.Join('\n', lines);
        lines[19_999] = "line20000=changed";
        var after = string.Join('\n', lines);
        before.Length.Should().BeGreaterThan(ChangeEdit.MaxText);

        var edit = ChangeEdits.Fit(new ChangeEdit { Path = "big.cfg", Before = before, After = after });

        edit.StartLine.Should().Be(19_997, "line 20000 changed, and three lines before it are kept");
        edit.Before.Split('\n').Should().Equal("line19997=value", "line19998=value", "line19999=value", "line20000=value", "line20001=value", "line20002=value", "line20003=value");
        edit.After.Split('\n')[3].Should().Be("line20000=changed");
    }
}
