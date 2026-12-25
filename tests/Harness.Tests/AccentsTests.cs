namespace TheKrystalShip.Harness.Tests;

/// <summary>Words are compared without their accents, however they were typed.</summary>
public class AccentsTests
{
    [Theory]
    [InlineData("MIÉRCOLES", "miercoles")]
    [InlineData("Força, el Pingüí i la caça", "forca, el pingui i la caca")]
    [InlineData("año", "ano")]
    [InlineData("Łódź 3,5 €", "łodz 3,5 €")]
    public void An_accent_is_taken_off_and_nothing_else(string written, string folded) => Accents.Fold(written).Should().Be(folded);
}
