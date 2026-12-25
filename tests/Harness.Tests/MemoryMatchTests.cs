using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The saved entries that share words with a message, shown beside it in the turn's reminder.</summary>
public class MemoryMatchTests
{
    private const string Una = "user-1";

    private static readonly byte[] SealedText = [0x51, 0x02, 0x9f, 0x44];

    private static async Task PutAsync(HarnessFixture fx, string key, MemoryWrite write)
    {
        using var client = fx.Client("kgsm");
        var put = await client.PutAsJsonAsync(HarnessRoutes.Memory(Una, key), write, AgentContractsJsonContext.Default.MemoryWrite);
        put.EnsureSuccessStatusCode();
    }

    private static async Task<string> MessageAsync(HarnessFixture fx, string prompt)
    {
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, prompt: prompt, conversation: "c-" + id);
        await stream.ReadToEndAsync();
        var user = fx.Scheduler.Requests.Last().Messages[^1];
        user.Role.Should().Be(LlmRole.User);
        return user.Content;
    }

    private static MemoryWrite Flat() => new()
    {
        Summary = "Holiday flat in Cadaqués: arrival details",
        Body = "Keys in the lockbox by the door, code 4471.\nWiFi network CasaMar, password marinada2026.",
        Always = false,
    };

    [Fact]
    public async Task A_kept_entry_that_shares_a_word_with_the_message_stands_beside_it_with_its_key_and_what_matched()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "flat", Flat());

        var message = await MessageAsync(fx, "What's the wifi password at the flat?");

        message.Should().StartWith("What's the wifi password at the flat?\n\n<system-reminder>");
        message.Should().Contain(
            "Saved entries that may bear on this message, best match first. Use one only when it bears on the request; "
            + "to read all of one, call the 'recall' tool with its key.\n"
            + "- key flat: Holiday flat in Cadaqués: arrival details (saved Friday 2026-10-09)\n");
        message.Should().Contain("password marinada2026");
        message.Should().EndWith("</system-reminder>");
    }

    [Fact]
    public async Task A_message_whose_only_shared_words_are_small_ones_or_numbers_gets_no_entry()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "flat", Flat());

        var message = await MessageAsync(fx, "What is 15% of 4471, by the way?");

        message.Should().NotContain("Saved entries").And.NotContain("Cadaqués");
    }

    [Fact]
    public async Task A_line_the_memory_block_shows_is_not_shown_again()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "car", new MemoryWrite { Summary = "The car is in the garage for repairs." });

        var message = await MessageAsync(fx, "Where is my car?");

        message.Should().NotContain("Saved entries");
        fx.Scheduler.Requests.Last().Messages[1].Content.Should().Contain("The car is in the garage for repairs.");
    }

    [Fact]
    public async Task An_expired_entry_is_shown_as_expired_and_a_private_one_by_its_title_alone()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:PrivateMemory"] = "true" });
        var other = fx;
        await PutAsync(fx, "dinner", new MemoryWrite
        {
            Summary = "Table for 4 at Divinum, Girona", Body = "Reservation confirmed for Saturday at 21:00.", Until = "2026-10-03",
            Always = false,
        });
        await PutAsync(other, "passport", new MemoryWrite { Summary = "Passport, photo page", Private = true, SealedBody = SealedText });

        var dinner = await MessageAsync(fx, "When is my dinner reservation at Divinum?");
        var passport = await MessageAsync(other, "What's my passport number?");

        dinner.Should().Contain("- key dinner: Table for 4 at Divinum, Girona (saved Friday 2026-10-09; EXPIRED 2026-10-03)\n");
        passport.Should().Contain("- key passport: Passport, photo page (private, opening it asks the person; saved Friday 2026-10-09)\n</system-reminder>");
    }

    [Fact]
    public async Task At_most_the_limit_is_shown_and_a_limit_of_zero_shows_none()
    {
        await using var limited = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MemoryMatchLimit"] = "2" });
        await using var none = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MemoryMatchLimit"] = "0" });
        foreach (var fx in new[] { limited, none })
        {
            for (var i = 1; i <= 4; i++)
                await PutAsync(fx, $"ticket-{i}", new MemoryWrite { Summary = $"Concert ticket {i}", Body = $"Row F, seat {i}.", Always = false });
        }

        var two = await MessageAsync(limited, "Which concert ticket is mine?");
        var zero = await MessageAsync(none, "Which concert ticket is mine?");

        two.Split("- key ticket-").Length.Should().Be(3);
        zero.Should().NotContain("Saved entries");
    }

    [Fact]
    public void The_content_words_drop_function_words_numbers_and_one_letter_words_and_fold_accents()
    {
        MemoryMatches.ContentWords("¿Cuál era la combinación del candado de mi taquilla en el gimnasio?")
            .Should().Equal("combinacion", "candado", "taquilla", "gimnasio");
        MemoryMatches.ContentWords("What's the gate for my Lisbon flight on the 3rd? Gate 12.")
            .Should().Equal("gate", "lisbon", "flight", "3rd");
        MemoryMatches.ContentWords("can you tell me what it is").Should().BeEmpty();
        // An accent may arrive as a mark of its own after its letter.
        MemoryMatches.ContentWords("¿Cua\u0301ndo es la cita del me\u0301dico?").Should().Equal("cita", "medico");
    }
}
