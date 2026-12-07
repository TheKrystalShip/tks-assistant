using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// One agent's knowledge: the sections of reference notes kept in the memory store under <see cref="MemoryOwners.Knowledge"/>,
/// read in every person's conversations with the agent. A section is a memory entry whose summary is its heading and
/// whose body is its text. The model writes drafts, searched by nobody; the people who manage the knowledge confirm a
/// write-up (the drafts of one source) as one piece, and a section they write by hand is confirmed as it is saved.
/// </summary>
internal sealed class KnowledgeBook(IMemoryStore memories, string plugin, Func<DateTimeOffset> now)
{
    private const string Owner = MemoryOwners.Knowledge;

    /// <summary>The group a section written by hand with neither a source nor a subject is listed under.</summary>
    internal const string DefaultGroup = "Notes";

    /// <summary>The words of <paramref name="text"/>: runs of anything but white space.</summary>
    public static int WordCount(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>The confirmed sections, by group and then heading.</summary>
    public async Task<KnowledgeList> ListAsync(CancellationToken cancellationToken) => new()
    {
        Sections =
        [
            .. (await StandingAsync(cancellationToken)).Where(m => m.Knowledge is { Draft: false })
                .Select(SectionOf)
                .OrderBy(s => s.Group, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Heading, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Key, StringComparer.Ordinal),
        ],
    };

    /// <summary>The write-ups waiting for confirmation, newest first, each with its drafts in the order they were written.</summary>
    public async Task<KnowledgeDrafts> DraftsAsync(CancellationToken cancellationToken)
    {
        var writeUps = (await StandingAsync(cancellationToken))
            .Where(m => m.Knowledge is { Draft: true })
            .GroupBy(m => m.Knowledge!.WriteUp ?? m.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var sections = group.OrderBy(m => m.WrittenAt).ThenBy(m => m.Key, StringComparer.Ordinal).ToList();
                var first = sections[0];
                var info = first.Knowledge!;
                return new KnowledgeWriteUp
                {
                    Id = group.Key,
                    Title = info.Source?.Title ?? info.Group,
                    Source = SourceOf(info.Source),
                    Conversation = ConversationOf(first),
                    LeftOut = info.LeftOut,
                    WrittenAt = first.WrittenAt,
                    Sections = [.. sections.Select(SectionOf)],
                };
            })
            .OrderByDescending(w => w.WrittenAt)
            .ToList();
        return new KnowledgeDrafts { WriteUps = writeUps };
    }

    /// <summary>
    /// A person's write of the section <paramref name="key"/>: a new key is a confirmed section; an existing confirmed one
    /// is rewritten and stays confirmed; an existing draft is rewritten and stays a draft, taken out or put back by
    /// <see cref="KnowledgeWrite.Out"/>, and the source it is given becomes the source of every draft of its write-up.
    /// A draft whose heading or text the person changed is theirs from then on.
    /// </summary>
    public async Task<Answer<KnowledgeSection>> WriteAsync(string key, KnowledgeWrite write, CancellationToken cancellationToken)
    {
        if (!MemoryOwners.IsKnowledgeKey(key) || key.Length > KnowledgeLimits.MaxKeyLength)
            return Answer<KnowledgeSection>.Refused(
                HarnessErrors.BadRequest,
                $"A section's key is {KnowledgeLimits.KeyPrefix} and then lower-case letters, digits and hyphens, "
                + $"at most {KnowledgeLimits.MaxKeyLength} characters.");
        if (Refusal(write.Heading, write.Text) is { } refused)
            return Answer<KnowledgeSection>.Refused(HarnessErrors.BadRequest, refused);

        var heading = write.Heading!.Trim();
        var text = write.Text!.Trim();
        var current = await memories.GetAsync(Owner, plugin, key, cancellationToken);
        if (write.Create == true && current is not null)
            return Answer<KnowledgeSection>.Refused(HarnessErrors.Conflict, $"A section already stands under {key}.");

        var info = current?.Knowledge;
        // Absent keeps what the section has; empty leaves it with none.
        var subject = write.Subject is null ? info?.Subject : Clean(write.Subject);
        var kind = write.Kind is null ? info?.Kind : KindOf(write.Kind);
        var group = Clean(write.Group) ?? info?.Group ?? Clean(write.Source?.Title) ?? subject ?? DefaultGroup;
        var source = write.Source is { } given ? SourceOf(given, group) : info?.Source;
        var at = now();
        var kept = info is { Draft: true }
            ? info with
            {
                Subject = subject,
                Kind = kind,
                Group = group,
                Source = source,
                Out = write.Out ?? info.Out,
                WrittenBy = heading != current!.Summary || text != current.Body ? KnowledgeWriters.Person : info.WrittenBy,
            }
            : new KnowledgeInfo(
                false, subject, group, source, info?.WriteUp, null, false, info?.LeftOut, at, KnowledgeWriters.Person, kind);
        var record = new MemoryRecord(key, heading, text, current?.WrittenAt ?? at, current?.Origin, plugin, Always: false)
        {
            Knowledge = kept,
        };
        await memories.WriteAsync(Owner, record, cancellationToken);

        // A write-up has one source: the one a draft is given is every draft's.
        if (info is { Draft: true, WriteUp: { } writeUp } && source != info.Source)
        {
            foreach (var other in await DraftsOfAsync(writeUp, cancellationToken))
            {
                if (other.Key != key && other.Knowledge!.Source != source)
                    await memories.WriteAsync(Owner, other with { Knowledge = other.Knowledge with { Source = source } }, cancellationToken);
            }
        }

        return Answer<KnowledgeSection>.Of(SectionOf(record));
    }

    /// <summary>
    /// The model's write of sections of one source, as drafts under keys made from their subject and heading. They join
    /// the write-up of the same source the same conversation is writing, while it waits to be confirmed, or begin a new
    /// one. A section whose heading the notes already hold, confirmed or in that write-up, is refused, naming the key.
    /// Nothing is written when any section is refused.
    /// </summary>
    public async Task<Answer<KnowledgeWriteUp>> WriteDraftsAsync(
        DraftSource source, IReadOnlyList<DraftSection> sections, string? origin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source.Title))
            return Answer<KnowledgeWriteUp>.Refused(HarnessErrors.BadRequest, "source_title is required: the title of the source the sections come from.");
        if (sections.Count == 0)
            return Answer<KnowledgeWriteUp>.Refused(HarnessErrors.BadRequest, "sections is empty: give the sections the source holds.");

        var standing = (await StandingAsync(cancellationToken)).ToDictionary(m => m.Key, StringComparer.Ordinal);
        var problems = new List<string>();
        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            if (Refusal(section.Heading, section.Text) is { } refused)
                problems.Add($"{Which(i, sections.Count)}{refused}");
            if (Clean(section.DiffersFrom) is { } differs
                && !(standing.TryGetValue(differs, out var existing) && existing.Knowledge is { Draft: false }))
                problems.Add($"{Which(i, sections.Count)}differs_from names {differs}, which is no confirmed section of the reference notes.");
        }

        var title = source.Title.Trim();
        // The same source written in the same conversation, still waiting: its drafts are one write-up.
        var joined = standing.Values.FirstOrDefault(m =>
            m.Knowledge is { Draft: true, WriteUp: not null } info && m.Origin == origin
            && string.Equals(info.Group, title, StringComparison.OrdinalIgnoreCase));
        var held = standing.Values
            .Where(m => m.Knowledge is { Draft: false } || (joined is not null && m.Knowledge?.WriteUp == joined.Knowledge!.WriteUp))
            .ToList();
        for (var i = 0; i < sections.Count; i++)
        {
            if (sections[i].Heading is not { } heading)
                continue;
            if (held.FirstOrDefault(m => SameHeading(m.Summary, heading)) is { } same)
                problems.Add(same.Knowledge!.Draft
                    ? $"{Which(i, sections.Count)}This write-up already holds \"{same.Summary}\" ({same.Key})."
                    : $"{Which(i, sections.Count)}The notes already hold \"{same.Summary}\" ({same.Key}); leave it out, or set differs_from to {same.Key} with a heading of its own if the source says otherwise.");
        }

        if (problems.Count > 0)
            return Answer<KnowledgeWriteUp>.Refused(HarnessErrors.BadRequest, string.Join(' ', problems), problems);

        var subject = Clean(source.Subject) ?? joined?.Knowledge!.Subject;
        var kept = joined?.Knowledge!.Source is { } earlier
            ? earlier with
            {
                Address = earlier.Address ?? Clean(source.Address),
                Licence = earlier.Licence ?? Clean(source.Licence),
                Attribution = earlier.Attribution ?? Clean(source.Attribution),
            }
            : new KnowledgeSource(title, Clean(source.Address), Clean(source.Licence), Clean(source.Attribution));
        var id = joined?.Knowledge!.WriteUp ?? "wu-" + Guid.NewGuid().ToString("N")[..12];
        var at = now();
        var taken = new HashSet<string>(standing.Keys, StringComparer.Ordinal);
        var written = new List<MemoryRecord>();
        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            var heading = section.Heading!.Trim();
            var key = UniqueKey(subject, heading, taken);
            taken.Add(key);
            written.Add(new MemoryRecord(key, heading, section.Text!.Trim(), at.AddTicks(i), origin, plugin, Always: false)
            {
                Knowledge = new KnowledgeInfo(
                    true, subject, joined?.Knowledge!.Group ?? title, kept, id, Clean(section.DiffersFrom), false, Clean(source.LeftOut) ?? joined?.Knowledge!.LeftOut, null,
                    KnowledgeWriters.Assistant),
            });
        }

        foreach (var record in written)
            await memories.WriteAsync(Owner, record, cancellationToken);
        var all = await DraftsOfAsync(id, cancellationToken);
        return Answer<KnowledgeWriteUp>.Of(new KnowledgeWriteUp
        {
            Id = id,
            Title = joined?.Knowledge!.Group ?? title,
            Source = SourceOf(kept),
            Conversation = ConversationOf(written[0]),
            LeftOut = Clean(source.LeftOut) ?? joined?.Knowledge!.LeftOut,
            WrittenAt = at,
            Sections = [.. all.OrderBy(m => m.WrittenAt).Select(SectionOf)],
        });
    }

    /// <summary>
    /// Confirms a write-up: each of its drafts not taken out becomes a confirmed section, and the ones taken out are
    /// dropped. Answers the confirmed sections.
    /// </summary>
    public async Task<Answer<KnowledgeList>> ConfirmAsync(string id, CancellationToken cancellationToken)
    {
        var drafts = await DraftsOfAsync(id, cancellationToken);
        if (drafts.Count == 0)
            return Answer<KnowledgeList>.Refused(HarnessErrors.NotFound, "No write-up with that id waits for confirmation.");

        var at = now();
        foreach (var draft in drafts)
        {
            if (draft.Knowledge!.Out)
            {
                await memories.ForgetAsync(Owner, plugin, draft.Key, cancellationToken);
                continue;
            }

            await memories.WriteAsync(
                Owner,
                draft with { Knowledge = draft.Knowledge with { Draft = false, Out = false, Differs = null, ConfirmedAt = at } },
                cancellationToken);
        }

        return Answer<KnowledgeList>.Of(await ListAsync(cancellationToken));
    }

    /// <summary>Drops every draft of a write-up, those taken out included.</summary>
    public async Task DiscardAsync(string id, CancellationToken cancellationToken)
    {
        foreach (var draft in await DraftsOfAsync(id, cancellationToken))
            await memories.ForgetAsync(Owner, plugin, draft.Key, cancellationToken);
    }

    /// <summary>Removes a section, confirmed or not; false when nothing stands under the key.</summary>
    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken) =>
        MemoryOwners.IsKnowledgeKey(key) && await memories.ForgetAsync(Owner, plugin, key, cancellationToken);

    /// <summary>The distinct subjects of the confirmed sections.</summary>
    public async Task<IReadOnlyList<string>> SubjectsAsync(CancellationToken cancellationToken) =>
    [
        .. (await StandingAsync(cancellationToken))
            .Where(m => m.Knowledge is { Draft: false, Subject: { Length: > 0 } })
            .Select(m => m.Knowledge!.Subject!)
            .Distinct(StringComparer.Ordinal),
    ];

    /// <summary>The wire form of a section.</summary>
    internal static KnowledgeSection SectionOf(MemoryRecord record)
    {
        var info = record.Knowledge!;
        return new KnowledgeSection
        {
            Key = record.Key,
            Heading = record.Summary,
            Text = record.Body,
            Subject = info.Subject,
            Group = info.Group,
            Kind = info.Kind,
            Source = SourceOf(info.Source),
            Draft = info.Draft,
            Out = info.Draft && info.Out ? true : null,
            WriteUp = info.WriteUp,
            Differs = info.Differs,
            WrittenBy = info.WrittenBy,
            Conversation = ConversationOf(record),
            WrittenAt = record.WrittenAt,
            ConfirmedAt = info.ConfirmedAt,
        };
    }

    private static string? ConversationOf(MemoryRecord record) =>
        record.Origin is { } origin ? ConversationKeys.Split(origin)?.ConversationId : null;

    private static KnowledgeSourceInfo? SourceOf(KnowledgeSource? source) => source is null
        ? null
        : new KnowledgeSourceInfo { Title = source.Title, Address = source.Address, Licence = source.Licence, Attribution = source.Attribution };

    // The source a person gave, titled with the section's group when it names none; null when it says nothing.
    private static KnowledgeSource? SourceOf(KnowledgeSourceInfo source, string group) =>
        Clean(source.Title) is null && Clean(source.Address) is null && Clean(source.Licence) is null && Clean(source.Attribution) is null
            ? null
            : new KnowledgeSource(Clean(source.Title) ?? group, Clean(source.Address), Clean(source.Licence), Clean(source.Attribution));

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>A kind as it is kept and compared: one word in lower case with the accents taken off; null for none.</summary>
    internal static string? KindOf(string? kind) =>
        KnowledgeSubjects.Words(kind) is { Count: > 0 } words ? string.Join('-', words) : null;

    // The sentence a person or the model reads when a section's heading or text cannot be kept; null when both can.
    private static string? Refusal(string? heading, string? text)
    {
        if (string.IsNullOrWhiteSpace(heading))
            return "A section needs a heading: the trouble or question it answers, naming its subject.";
        if (string.IsNullOrWhiteSpace(text))
            return $"The section \"{heading.Trim()}\" has no text.";
        var words = WordCount(text);
        return words > KnowledgeLimits.MaxWords
            ? $"The section \"{heading.Trim()}\" is {words} words and the most is {KnowledgeLimits.MaxWords}. Split it at a sub-heading."
            : null;
    }

    // Which section a refusal is about, when a write names more than one.
    private static string Which(int index, int count) => count == 1 ? "" : $"Section {index + 1}: ";

    // Two headings name the same section when their words are the same, accents and case aside.
    private static bool SameHeading(string a, string b) =>
        KnowledgeSubjects.Words(a).SequenceEqual(KnowledgeSubjects.Words(b), StringComparer.Ordinal);

    private async Task<IReadOnlyList<MemoryRecord>> StandingAsync(CancellationToken cancellationToken) =>
        [.. (await memories.ListAsync(Owner, plugin, cancellationToken)).Where(m => m.Knowledge is not null)];

    private async Task<IReadOnlyList<MemoryRecord>> DraftsOfAsync(string id, CancellationToken cancellationToken) =>
        [.. (await StandingAsync(cancellationToken)).Where(m => m.Knowledge is { Draft: true } info && info.WriteUp == id)];

    /// <summary>
    /// A key made from the subject and the heading: <c>kn-valheim-friends-cannot-join</c> for "Valheim: friends cannot
    /// join" of the subject Valheim, with <c>-2</c>, <c>-3</c> and so on when a key is taken.
    /// </summary>
    internal static string UniqueKey(string? subject, string heading, ISet<string> taken)
    {
        var slugSubject = MemoryKey.Sanitize(subject);
        var slugHeading = MemoryKey.Sanitize(heading) ?? "section";
        var slug = slugSubject is null || slugHeading.StartsWith(slugSubject, StringComparison.Ordinal)
            ? slugHeading
            : $"{slugSubject}-{slugHeading}";
        for (var n = 1; ; n++)
        {
            var suffix = n == 1 ? "" : $"-{n}";
            var room = KnowledgeLimits.MaxKeyLength - KnowledgeLimits.KeyPrefix.Length - suffix.Length;
            var key = KnowledgeLimits.KeyPrefix + slug[..Math.Min(slug.Length, room)].TrimEnd('-') + suffix;
            if (!taken.Contains(key))
                return key;
        }
    }
}

/// <summary>Where a write-up's sections came from, as the model gave it.</summary>
internal sealed record DraftSource(
    string? Title, string? Subject, string? Address, string? Licence, string? Attribution, string? LeftOut);

/// <summary>One section of a write-up, as the model gave it.</summary>
internal sealed record DraftSection(string? Heading, string? Text, string? DiffersFrom);
