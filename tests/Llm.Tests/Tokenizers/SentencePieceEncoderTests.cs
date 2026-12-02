using FluentAssertions;

using TheKrystalShip.Llm.Tokenizers;

using Xunit;

using static TheKrystalShip.Llm.Tests.Tokenizers.TokenizerBytes;

namespace TheKrystalShip.Llm.Tests.Tokenizers;

/// <summary>
/// The encoder gives the ids Google's SentencePiece gave, frozen in <c>cases.tsv</c> for models trained
/// with the target model's settings and for variants of them, and it refuses a model it would miscount.
/// </summary>
public sealed class SentencePieceEncoderTests
{
    public static TheoryData<string> Variants()
    {
        var data = new TheoryData<string>();
        foreach (string name in TokenizerFixtures.Variants())
            data.Add(name);
        return data;
    }

    private static SentencePieceEncoder Load(byte[] model)
    {
        var result = SentencePieceEncoder.Load(model);
        result.Succeeded.Should().BeTrue(result.Reason);
        return result.Encoder!;
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void Ids_match_the_reference_for_every_frozen_input(string variant)
    {
        var encoder = Load(TokenizerFixtures.Model(variant));
        var cases = TokenizerFixtures.Cases(variant);
        cases.Should().NotBeEmpty();

        var wrong = cases.Where(c => !encoder.Encode(c.Text).SequenceEqual(c.Ids)).Select(c => c.Text).ToList();
        wrong.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void Count_is_the_length_of_the_ids(string variant)
    {
        var encoder = Load(TokenizerFixtures.Model(variant));
        foreach (var c in TokenizerFixtures.Cases(variant))
            encoder.Count(c.Text).Should().Be(c.Ids.Length, c.Text);
    }

    [Fact]
    public void Two_spaces_before_a_word_join_the_word_as_one_piece_when_the_model_does_not_split_on_whitespace()
    {
        // The vocabulary holds the pieces "tion" and "▁▁tion". A tokenizer that cut at whitespace would
        // give "▁" then "▁tion", a count of 3; the reference gives 2.
        var encoder = Load(TokenizerFixtures.Model("bpe"));

        encoder.Count("tion  tion").Should().Be(2);
        encoder.Count("x   x").Should().Be(3);
    }

    [Fact]
    public void A_model_padded_with_zero_bytes_loads_and_encodes_the_same()
    {
        byte[] model = TokenizerFixtures.Model("bpe");
        byte[] padded = [.. model, .. new byte[16 * 1024 - model.Length % (16 * 1024)]];

        var plain = Load(model);
        var withPadding = Load(padded);

        foreach (var c in TokenizerFixtures.Cases("bpe"))
            withPadding.Encode(c.Text).Should().Equal(plain.Encode(c.Text));
    }

    [Fact]
    public void Data_after_a_zero_tag_is_not_padding_and_is_malformed()
    {
        byte[] model = [.. TokenizerFixtures.Model("bpe"), 0, 0, 0x41];

        SentencePieceEncoder.Load(model).Refusal.Should().Be(TokenizerRefusal.Malformed);
    }

    [Fact]
    public void A_load_from_a_stream_gives_the_same_encoder_as_one_from_bytes()
    {
        byte[] model = TokenizerFixtures.Model("bpe");
        using var stream = new MemoryStream(model);
        var result = SentencePieceEncoder.Load(stream);

        result.Succeeded.Should().BeTrue();
        result.Encoder!.VocabularySize.Should().Be(Load(model).VocabularySize);
    }

    [Fact]
    public void Fields_the_reader_does_not_use_are_skipped()
    {
        byte[] model = [.. TokenizerFixtures.Model("bpe"), .. VarintField(90, 7), .. Utf8Field(91, "ignored")];
        var encoder = Load(model);

        encoder.Encode("tokenizer").Should().Equal(Load(TokenizerFixtures.Model("bpe")).Encode("tokenizer"));
    }

    [Fact]
    public void A_unigram_model_is_refused_rather_than_counted()
    {
        var result = SentencePieceEncoder.Load(SmallModel(modelType: 1, NormalizerSpec(Utf8Field(1, "identity"))));

        result.Succeeded.Should().BeFalse();
        result.Refusal.Should().Be(TokenizerRefusal.UnsupportedModelType);
        result.Reason.Should().NotBeEmpty();
    }

    [Fact]
    public void A_model_with_no_trainer_spec_is_the_default_unigram_and_is_refused()
    {
        byte[] model = [.. Piece("<unk>", 0, 2), .. Piece("a", -1, 1)];

        SentencePieceEncoder.Load(model).Refusal.Should().Be(TokenizerRefusal.UnsupportedModelType);
    }

    [Fact]
    public void A_bpe_model_with_the_identity_normalizer_loads()
    {
        var result = SentencePieceEncoder.Load(SmallModel(modelType: 2, NormalizerSpec(Utf8Field(1, "identity"), VarintField(3, 0))));

        result.Succeeded.Should().BeTrue(result.Reason);
        result.Encoder!.Encode("ab").Should().Equal(3);
    }

    [Theory]
    [InlineData("nmt_nfkc")]
    [InlineData("nfkc")]
    [InlineData("nmt_nfkc_cf")]
    public void A_named_normalizer_other_than_identity_is_refused(string name)
    {
        var result = SentencePieceEncoder.Load(SmallModel(modelType: 2, NormalizerSpec(Utf8Field(1, name))));

        result.Succeeded.Should().BeFalse();
        result.Refusal.Should().Be(TokenizerRefusal.UnsupportedNormalizer);
    }

    [Fact]
    public void A_normalizer_with_a_character_map_is_refused_whatever_its_name()
    {
        var result = SentencePieceEncoder.Load(
            SmallModel(modelType: 2, NormalizerSpec(Utf8Field(1, "identity"), LengthDelimited(2, [1, 2, 3, 4]))));

        result.Refusal.Should().Be(TokenizerRefusal.UnsupportedNormalizer);
    }

    [Fact]
    public void A_user_defined_piece_with_a_space_is_refused_while_extra_whitespace_is_removed()
    {
        byte[] model = SmallModel(2, NormalizerSpec(VarintField(4, 1)), Piece("a  b", 0, 4));

        SentencePieceEncoder.Load(model).Refusal.Should().Be(TokenizerRefusal.UnsupportedSetting);
    }

    [Fact]
    public void A_model_with_no_unknown_piece_is_refused()
    {
        byte[] model = [.. Piece("a", -1, 1), .. TrainerSpec(VarintField(3, 2))];

        SentencePieceEncoder.Load(model).Refusal.Should().Be(TokenizerRefusal.Malformed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void A_model_cut_inside_its_first_piece_is_malformed(int keep)
    {
        byte[] model = TokenizerFixtures.Model("bpe");

        var result = SentencePieceEncoder.Load(model.AsSpan(0, keep));

        result.Succeeded.Should().BeFalse();
        result.Refusal.Should().Be(TokenizerRefusal.Malformed);
    }

    [Fact]
    public void Bytes_that_are_not_a_model_are_malformed()
    {
        var result = SentencePieceEncoder.Load("not a model at all, just text"u8);

        result.Succeeded.Should().BeFalse();
        result.Refusal.Should().Be(TokenizerRefusal.Malformed);
    }

    [Fact]
    public void A_character_outside_the_vocabulary_becomes_its_byte_pieces()
    {
        var encoder = Load(TokenizerFixtures.Model("bpe"));

        // U+10FFFF is four bytes F4 8F BF BF and no piece spans it.
        int[] ids = encoder.Encode("\U0010FFFF");

        ids.Should().HaveCount(4);
        ids.Should().OnlyContain(id => id > 3);
    }

    [Fact]
    public void A_model_without_byte_fallback_gives_one_unknown_id_for_a_run_of_unknown_characters()
    {
        var encoder = Load(TokenizerFixtures.Model("default"));

        // The first id is the dummy prefix this model puts before the text.
        encoder.Encode("\U0010FFFF\U0010FFFF").Skip(1).Should().Equal(3);
    }

    [Fact]
    public void Empty_text_has_no_tokens()
    {
        var encoder = Load(TokenizerFixtures.Model("bpe"));

        encoder.Count("").Should().Be(0);
        encoder.Encode("").Should().BeEmpty();
    }

    [Fact]
    public void Encoders_share_across_threads_with_the_same_answers()
    {
        var encoder = Load(TokenizerFixtures.Model("bpe"));
        var cases = TokenizerFixtures.Cases("bpe");

        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.For(0, 8, _ =>
        {
            foreach (var c in cases)
            {
                if (!encoder.Encode(c.Text).SequenceEqual(c.Ids))
                    failures.Add(c.Text);
            }
        });

        failures.Should().BeEmpty();
    }

    private static byte[] ModelWithBos(int? bosId)
    {
        byte[] bos = bosId is { } id ? VarintField(41, unchecked((ulong)(long)id)) : [];
        return
        [
            .. Piece("<unk>", 0, 2),
            .. Piece("<s>", 0, 3),
            .. Piece("a", -1, 1),
            .. TrainerSpec(VarintField(3, 2), bos),
            .. NormalizerSpec(Utf8Field(1, "identity"), VarintField(3, 0)),
        ];
    }

    [Fact]
    public void A_model_whose_declared_start_piece_is_a_control_piece_has_one_start_token()
    {
        Load(ModelWithBos(bosId: 1)).StartTokens.Should().Be(1);
        Load(ModelWithBos(bosId: null)).StartTokens.Should().Be(1, "the declared default is piece 1");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(99)]
    public void A_model_with_no_start_piece_has_no_start_tokens(int bosId)
    {
        // -1 declares none; 2 is an ordinary piece and 99 is out of the vocabulary.
        Load(ModelWithBos(bosId)).StartTokens.Should().Be(0);
    }

    [Fact]
    public void The_count_of_a_text_leaves_the_start_tokens_out()
    {
        var encoder = Load(ModelWithBos(bosId: 1));

        encoder.Count("a").Should().Be(encoder.Encode("a").Length);
        encoder.StartTokens.Should().Be(1);
    }
}
