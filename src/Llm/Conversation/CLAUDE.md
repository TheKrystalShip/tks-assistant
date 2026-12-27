# CLAUDE.md

The stores of the one SQLite file, which the harness's own tables and tks-embedding's engine share.

## A new kind of entry in the log

`conversation_entries` holds everything that happens in a conversation. A kind is decided in
`SqliteConversationStore`, and no test lists the kinds:

1. its `Kind*` constant;
2. `NotBookkeepingSql`, when it is about the conversation and not something said in it. Left out, the entry counts as
   activity: the conversation moves up its person's list, and a deleted one comes back, because the entry is newer
   than its tombstone;
3. the kinds `LoadOwnEntries` reads or skips. Left out, the row is read as a turn, whose `required` members make it
   throw, and the conversation cannot be opened;
4. the two lists at the top of that loop, when it belongs to a turn, so that a branch and a rewind hide it.

An older harness cannot read a conversation that holds a kind it does not know, so rolling back loses those
conversations until it rolls forward. The kinds nothing writes (`moved`, `schedule*`) stay listed: stored files hold
them.

## Writing

- **Every write takes `_index?.Hold()` inside `_writeGate`;** `Insert` does it. The hold is the engine's write lock:
  the engine writes the same file in long transactions, and a write that does not wait for it fails with "database is
  locked", under load only. `ConversationStoreHoldTests` lists the writes by hand, so add a new one there.
- **Nothing called under the hold writes through a store.** The callbacks of `ITurnIndex` and `IMemoryIndex` get the
  connection and the transaction, and use the stores' static methods with them. The lock is not re-entrant, so an
  instance method hangs, with no message.
- **An entry that ends, hides or removes a turn goes through `InsertIndexed`,** which tells the search of past
  conversations in the same transaction. With `Insert` everything works, and what the person deleted is still found.
- **Text the model was shown is rewritten with `RewriteShown` or `RewriteTurn` alone.** They also drop its `cleared`
  line, which finds its result by call id and length. Other SQL leaves a line that still holds part of what was to be
  forgotten.
- **Which write of a memory stands is decided by its date, then by its row** (`StandingSql`). A write dated before the
  key's newest entry, a tombstone included, reports success and changes nothing.

## Querying

- **`json_extract` over the log needs a filter on `kind`.** A checkpoint's payload is plain text and a tombstone's is
  empty: one such row fails the whole query with "malformed JSON", and only a conversation that was compacted or
  deleted has one.
- **A query by turn key repeats the kinds of `ix_conversation_turn_key` word for word,** or SQLite passes the index by
  and scans the log.

## The schema

- **A new table or index needs no version:** each store creates its own. It does need a row in `HoldingsList`
  (`src/Harness.Core/Holdings`), which says what becomes of it when a person's things are erased.
- **A change to a table, or to what its rows mean, is a step in `StoreSchema.Ensure`,** never in a store's
  constructor: whichever store opens the file first stamps it, and the others then take it as current.
  `StoreSchemaVersion` in `SqliteMemoryStoreTests` moves with it.
- **A new property of `MemoryRecord` is dropped silently** unless it is in `MemoryPayload`, in the write and in the
  read of `SqliteMemoryStore`, and in `LocalHarness.WriteMemoryAsync` and `WritePrivateAsync`, which build the record
  anew when a person corrects an entry.
