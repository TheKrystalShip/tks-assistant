namespace TheKrystalShip.Llm.Context;

/// <summary>
/// Where the token ratios <see cref="TokenCalibration"/> has learned are kept between runs. A ratio belongs to the
/// model it was learned for: another model's tokenizer counts the same text differently.
/// </summary>
public interface ICalibrationStore
{
    /// <summary>The characters per token each prompt family was last saved with for <paramref name="model"/>.</summary>
    IReadOnlyDictionary<string, double> Load(string model);

    /// <summary>Saves <paramref name="ratio"/> as what <paramref name="family"/> measured for <paramref name="model"/>.</summary>
    void Save(string family, string model, double ratio);
}
