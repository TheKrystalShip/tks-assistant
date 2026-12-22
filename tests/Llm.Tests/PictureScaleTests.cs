using System.Text.Json;

using FluentAssertions;

using StbImageSharp;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>Every picture reaches the model at the size it reads: whole tiles that fill the budget and never pass it.</summary>
public class PictureScaleTests
{
    private static readonly PictureBudget Budget = new(48, 1120);

    [Theory]
    [InlineData(3840, 2160, 2112, 1200)]
    [InlineData(1920, 1080, 2112, 1200)]
    [InlineData(960, 960, 1584, 1584)]
    [InlineData(1, 1, 1584, 1584)]
    [InlineData(2112, 1200, 2112, 1200)]
    public void A_picture_is_scaled_up_or_down_to_whole_tiles_that_fill_the_budget(int width, int height, int toWidth, int toHeight) =>
        Budget.Size(width, height).Should().Be((toWidth, toHeight));

    [Fact]
    public void No_shape_passes_the_budget_or_loses_a_side()
    {
        foreach (var tokens in new[] { 70, 140, 280, 560, 1120 })
            for (var width = 1; width < 9000; width = width * 3 / 2 + 1)
                for (var height = 1; height < 9000; height = height * 3 / 2 + 1)
                {
                    var (w, h) = new PictureBudget(48, tokens).Size(width, height);
                    (w % 48, h % 48).Should().Be((0, 0));
                    (w / 48 * (h / 48)).Should().BeInRange(1, tokens, $"{width}x{height} at {tokens}");
                }
    }

    [Theory]
    [InlineData(400, 300)]
    [InlineData(4000, 3000)]
    public void What_a_picture_shows_stays_where_it_is(int width, int height)
    {
        // White, with a dark block over its middle tenth.
        var pixels = new byte[width * height * 3];
        Array.Fill(pixels, (byte)255);
        for (var y = height * 45 / 100; y < height * 55 / 100; y++)
            pixels.AsSpan((y * width + width * 45 / 100) * 3, width / 10 * 3).Fill(20);

        var fitted = PictureScale.Fit(new LlmImage("image/png", PictureScale.Png(pixels, width, height), "a.png"), Budget);
        var read = ImageResult.FromMemory(fitted.Bytes, ColorComponents.RedGreenBlue);

        (read.Width, read.Height).Should().Be(Budget.Size(width, height));
        fitted.Name.Should().Be("a.png");
        byte At(double x, double y) => read.Data[((int)(y * read.Height) * read.Width + (int)(x * read.Width)) * 3];
        ((int)At(.5, .5)).Should().BeInRange(18, 22);
        ((int)At(.46, .46)).Should().BeInRange(18, 22);
        ((int)At(.54, .54)).Should().BeInRange(18, 22);
        At(.44, .5).Should().BeGreaterThan(250);
        At(.5, .56).Should().BeGreaterThan(250);
    }

    [Fact]
    public void A_picture_that_fits_or_cannot_be_read_goes_as_it_is()
    {
        var fits = new LlmImage("image/png", PictureScale.Png(new byte[2112 * 1200 * 3], 2112, 1200));
        var unreadable = new LlmImage("image/png", [1, 2, 3]);

        PictureScale.Fit(fits, Budget).Should().BeSameAs(fits);
        PictureScale.Fit(unreadable, Budget).Should().BeSameAs(unreadable);
    }

    [Fact]
    public void Gemma_is_sent_pictures_at_its_size_and_a_family_that_names_none_as_they_are()
    {
        var picture = new LlmImage("image/png", PictureScale.Png(new byte[96 * 96 * 3], 96, 96));

        LlmImage Sent(string family, string variant) => LlamaCppRequestBuilder.Build(
            new LlmBackendOptions(), new LlamaCppOptions(), [LlmMessage.User("What is it?", [picture])], null, stream: false,
            model: ModelProfileSource.Declared(family, variant)).Messages[0].Content.Images![0];

        var read = ImageResult.FromMemory(Sent("gemma4", "12b").Bytes, ColorComponents.RedGreenBlue);
        (read.Width, read.Height).Should().Be((1584, 1584));
        Sent("qwen3.5", "9b").Should().BeSameAs(picture);
    }

    [Fact]
    public void The_thoughts_of_a_turn_outlast_the_pictures_its_tools_show()
    {
        LlmMessage Look(string thought, string id) =>
            LlmMessage.AssistantToolCalls([new LlmToolCall(new Tool("look"), JsonDocument.Parse("{}").RootElement, id)]) with { Reasoning = thought };
        IReadOnlyList<LlmMessage> messages =
        [
            LlmMessage.User("Open the settings."),
            Look("I need to see the screen.", "a"),
            LlmMessage.Tool(new Tool("look"), "The desktop.", "a"),
            LlmMessage.User("[The tool's picture]") with { FromTool = true },
        ];

        LlamaCppChatRequest Build(IReadOnlyList<LlmMessage> said, bool think = true) => LlamaCppRequestBuilder.Build(
            new LlmBackendOptions(), new LlamaCppOptions(), said, null, stream: false, new LlmRequestOptions { Think = think },
            ModelProfileSource.Declared("gemma4", "12b"));

        var shown = Build(messages);
        shown.Messages[1].ReasoningContent.Should().Be("I need to see the screen.");
        shown.ChatTemplateKwargs.Should().Contain("preserve_thinking", true);

        // Without a picture the template keeps them itself; the person's next message drops them; and none go without thinking.
        Build([.. messages.Take(3)]).ChatTemplateKwargs.Should().NotContainKey("preserve_thinking");
        Build([.. messages, LlmMessage.User("And now?")]).Messages.Should().OnlyContain(m => m.ReasoningContent == null);
        Build(messages, think: false).Messages.Should().OnlyContain(m => m.ReasoningContent == null);
    }
}
