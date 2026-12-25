# The test set

What one invented person, Nora, said to an assistant during 2026, and what she asks about it on Friday 18 December 2026 at 19:00. Everything here is made up. Nothing comes from a live
conversation or from anybody's memory.

- `conversations/*.txt`: the conversations. `# c12 es` opens one, with its id and the language Nora writes it in. `@ 2026-02-18 22:14` gives the time of the turns below it, so one conversation can go on
  another day. A line that starts with `> ` is what Nora wrote, and what follows is the assistant's reply. Turns are counted from 1 in each conversation: `c12.3` is the third of c12.
- `questions.json`: the questions, each with its kind and the turns that answer it.
- `ordinary.json`: messages that want nothing from the past. They show what a search nobody asked for would put into an ordinary conversation.

## Labels

A turn answers a question when somebody shown that turn alone, with its date, could answer it. Several turns may each answer. `old` names turns that hold a value that has changed since.
`said` is the right answer, for a reader, and `holds` is a pattern a reply with the right answer matches.

| Kind | The question |
|---|---|
| `plain` | shares its words with the turn |
| `reworded` | is in the conversation's language with other words |
| `language` | is in another language than the conversation |
| `time` | names a time ("last month") |
| `changed` | is about something said twice and changed since; the newest is right |
| `alike` | has a look-alike elsewhere: two garages, two trips, two passwords |
| `never` | has no answer in the set, though something near it was talked about |

The labels were checked before any search ran: a reader who was given the turns and the questions, and neither the labels nor the kinds, named the turns that answer each.

The questions fall into two halves by their place within their kind: the odd ones choose a floor or a threshold, the even ones report what it does.
