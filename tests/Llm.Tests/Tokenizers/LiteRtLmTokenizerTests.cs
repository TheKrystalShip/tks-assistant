using FluentAssertions;

using TheKrystalShip.Llm.Tokenizers;

using Xunit;

using static TheKrystalShip.Llm.Tests.Tokenizers.TokenizerBytes;

namespace TheKrystalShip.Llm.Tests.Tokenizers;

/// <summary>
/// The tokenizer is found through the header's declared section types, in a file built here and in the
/// head of a real model file.
/// </summary>
public sealed class LiteRtLmTokenizerTests
{
    private const byte Generic = 1;
    private const byte TfLiteModel = 3;
    private const byte SpTokenizer = 4;
    private const byte LlmMetadata = 5;
    private const byte HfTokenizer = 6;

    [Fact]
    public void The_head_of_a_real_file_declares_its_tokenizer_section()
    {
        var section = LiteRtLmTokenizer.Locate(TokenizerFixtures.Read("litertlm-head.bin"));

        section.Found.Should().BeTrue(section.Reason);
        section.Begin.Should().Be(32768);
        section.End.Should().Be(4721781);
    }

    [Fact]
    public void The_head_alone_cannot_load_a_tokenizer_whose_bytes_it_does_not_hold()
    {
        using var head = new MemoryStream(TokenizerFixtures.Read("litertlm-head.bin"));

        var result = LiteRtLmTokenizer.Load(head);

        result.Succeeded.Should().BeFalse();
        result.Refusal.Should().Be(TokenizerRefusal.Malformed);
    }

    [Fact]
    public void A_built_file_gives_the_tokenizer_among_other_sections_whatever_their_order_and_size()
    {
        byte[] model = TokenizerFixtures.Model("bpe");
        byte[] file = LiteRtLmFile(
        [
            (LlmMetadata, new byte[12 * 1024]),
            (TfLiteModel, new byte[70 * 1024]),
            (SpTokenizer, model),
            (Generic, new byte[5000]),
        ]);

        using var stream = new MemoryStream(file);
        var result = LiteRtLmTokenizer.Load(stream);

        result.Succeeded.Should().BeTrue(result.Reason);
        var expected = SentencePieceEncoder.Load(model).Encoder!;
        foreach (var c in TokenizerFixtures.Cases("bpe"))
            result.Encoder!.Encode(c.Text).Should().Equal(expected.Encode(c.Text));
    }

    [Fact]
    public void A_tokenizer_section_padded_with_zeros_to_its_end_offset_loads()
    {
        byte[] file = LiteRtLmFile([(SpTokenizer, TokenizerFixtures.Model("bpe"))], padSectionTo: 100_000);

        using var stream = new MemoryStream(file);

        LiteRtLmTokenizer.Load(stream).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void The_section_is_chosen_by_its_declared_type_and_not_by_its_size_or_position()
    {
        // The bigger section comes first and holds a model too, but is declared a generic blob.
        byte[] file = LiteRtLmFile(
        [
            (Generic, new byte[200_000]),
            (SpTokenizer, TokenizerFixtures.Model("default")),
        ]);

        using var stream = new MemoryStream(file);
        var result = LiteRtLmTokenizer.Load(stream);

        result.Succeeded.Should().BeTrue(result.Reason);
        result.Encoder!.VocabularySize.Should().Be(SentencePieceEncoder.Load(TokenizerFixtures.Model("default")).Encoder!.VocabularySize);
    }

    [Fact]
    public void A_huggingface_tokenizer_is_refused()
    {
        byte[] file = LiteRtLmFile([(TfLiteModel, new byte[100]), (HfTokenizer, new byte[100])]);

        using var stream = new MemoryStream(file);
        var result = LiteRtLmTokenizer.Load(stream);

        result.Succeeded.Should().BeFalse();
        result.Refusal.Should().Be(TokenizerRefusal.HuggingFaceTokenizer);
    }

    [Fact]
    public void A_file_with_no_tokenizer_section_says_so()
    {
        byte[] file = LiteRtLmFile([(TfLiteModel, new byte[100])]);

        using var stream = new MemoryStream(file);

        LiteRtLmTokenizer.Load(stream).Refusal.Should().Be(TokenizerRefusal.NoTokenizer);
    }

    [Fact]
    public void A_header_with_no_section_metadata_says_there_is_no_tokenizer()
    {
        byte[] header = LiteRtLmHeader([], withSectionMetadata: false);

        LiteRtLmTokenizer.Locate(header).Refusal.Should().Be(TokenizerRefusal.NoTokenizer);
    }

    [Fact]
    public void A_tokenizer_section_that_is_not_a_model_is_malformed()
    {
        byte[] file = LiteRtLmFile([(SpTokenizer, "this is not a model"u8.ToArray())]);

        using var stream = new MemoryStream(file);

        LiteRtLmTokenizer.Load(stream).Refusal.Should().Be(TokenizerRefusal.Malformed);
    }

    [Fact]
    public void A_tokenizer_section_whose_model_is_not_bpe_is_refused_with_the_models_reason()
    {
        byte[] file = LiteRtLmFile([(SpTokenizer, SmallModel(modelType: 1))]);

        using var stream = new MemoryStream(file);

        LiteRtLmTokenizer.Load(stream).Refusal.Should().Be(TokenizerRefusal.UnsupportedModelType);
    }

    [Fact]
    public void A_file_that_does_not_start_with_the_magic_is_malformed()
    {
        byte[] file = LiteRtLmFile([(SpTokenizer, TokenizerFixtures.Model("bpe"))]);
        file[0] = (byte)'X';

        using var stream = new MemoryStream(file);

        LiteRtLmTokenizer.Load(stream).Refusal.Should().Be(TokenizerRefusal.Malformed);
    }

    [Fact]
    public void A_file_cut_inside_its_tokenizer_section_is_malformed()
    {
        byte[] file = LiteRtLmFile([(SpTokenizer, TokenizerFixtures.Model("bpe"))]);

        using var stream = new MemoryStream(file, 0, 40 * 1024);

        LiteRtLmTokenizer.Load(stream).Refusal.Should().Be(TokenizerRefusal.Malformed);
    }

    [Fact]
    public void A_header_whose_offsets_point_outside_itself_is_malformed_and_never_throws()
    {
        byte[] header = LiteRtLmHeader([new Section(32768, 40000, SpTokenizer)]);
        // The root table's offset to the section metadata becomes huge.
        BitConverter.GetBytes(0x7FFFFF00u).CopyTo(header, 32 + 20);

        LiteRtLmTokenizer.Locate(header).Refusal.Should().Be(TokenizerRefusal.Malformed);
    }
}
