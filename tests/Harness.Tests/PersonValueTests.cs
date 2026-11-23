using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The forms a person field's value takes, written alike whoever wrote it.</summary>
public class PersonValueTests
{
    private static readonly PersonOptions Limits = new();

    private static PersonField Field(string type, params string[] options) =>
        new() { Key = "f", Label = "F", Type = type, Options = options.Length > 0 ? options : null };

    [Theory]
    [InlineData(PersonFieldTypes.Text, "  lives   in\nGirona ", "lives in Girona")]
    [InlineData(PersonFieldTypes.Date, "1990-05-02", "1990-05-02")]
    [InlineData(PersonFieldTypes.Date, "02-29", "02-29")]
    [InlineData(PersonFieldTypes.Time, "7:30", "07:30")]
    [InlineData(PersonFieldTypes.Hours, "22:00 - 7:00", "22:00-07:00")]
    [InlineData(PersonFieldTypes.Hours, "9:00 to 17:30", "09:00-17:30")]
    public void A_value_is_stored_in_its_types_form(string type, string written, string stored)
    {
        PersonValues.Value(Field(type), written, Limits).Value.Should().Be(stored);
    }

    [Theory]
    [InlineData(PersonFieldTypes.Date, "5 May", "yyyy-MM-dd")]
    [InlineData(PersonFieldTypes.Date, "02-30", "yyyy-MM-dd")]
    [InlineData(PersonFieldTypes.Time, "half seven", "HH:mm")]
    [InlineData(PersonFieldTypes.Hours, "evenings", "HH:mm-HH:mm")]
    [InlineData(PersonFieldTypes.Text, "   ", "needs a value")]
    [InlineData(PersonFieldTypes.People, "Ana", "is a list")]
    public void A_value_of_the_wrong_form_is_refused_naming_the_form(string type, string written, string named)
    {
        PersonValues.Value(Field(type), written, Limits).Error.Should().Contain(named);
    }

    [Fact]
    public void A_choice_is_stored_as_its_option_whatever_its_case()
    {
        var field = Field(PersonFieldTypes.Choice, "public transport", "car");

        PersonValues.Value(field, "Public Transport", Limits).Value.Should().Be("public transport");
        PersonValues.Value(field, "plane", Limits).Error.Should().Contain("public transport, car");
    }

    [Fact]
    public void An_entry_keeps_only_the_details_of_its_kind_and_a_list_refuses_a_name_twice()
    {
        var people = Field(PersonFieldTypes.People);

        var entry = PersonValues.Entry(people, new PersonEntry { Name = "Ana", Relation = "sister", Kind = "dog", Birthday = "1990-5-02" }, Limits);
        entry.Error.Should().Contain("birthday");
        PersonValues.Entry(people, new PersonEntry { Name = "Ana", Relation = "sister", Kind = "dog" }, Limits).Value!.Kind.Should().BeNull();

        PersonValues.Entries(people, [new PersonEntry { Name = "Ana" }, new PersonEntry { Name = "ana" }], Limits).Error
            .Should().Contain("twice");
    }

    [Fact]
    public void A_list_renders_each_entry_with_its_details()
    {
        var fact = new TheKrystalShip.Llm.Models.PersonFactRecord(
            "people", null, [new("Ana", "sister", null, null, "05-02"), new("Marc", null, null, null, null)], DateTimeOffset.UtcNow, null, "p");

        PersonValues.Render(fact).Should().Be("Ana (sister, birthday 2 May); Marc");
    }
}
