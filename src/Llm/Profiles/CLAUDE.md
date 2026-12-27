# CLAUDE.md

## A new model family or variant

The harness starts whatever is missing here and runs with less:

1. **`ModelFamilies`:** the variant, and a new family in `All`. An undeclared or misspelt one runs the generic
   profile, with an error in the log and in `GET /status`.
2. **A dialect for each backend it runs on,** if only an empty `new DialectSettings()`: without one, `GET /status`
   says that the family is not registered there.
3. **`ProbeMarkers`** from what the served template really renders. With none, a rightly declared family is reported
   as a mismatch for good. The renders in `ModelProfileTests` are written by hand, so a green test does not prove the
   markers.
4. **Barred tokens** that are one token each on that server. One that is several is skipped with nothing said, and its
   guard is not there.
5. **The base prompt,** `src/Harness/prompts/base.<family>-<variant>.md`. A test asks for the file; its content and
   its golden are checked only once `BasePromptFileTests` and `GoldenTests` name it in their `[InlineData]`.
6. **The model's file:** a section in `deploy/model-server/presets.ini.example` and a line in
   `deploy/model-server/fetch-models.sh`. A host's own presets are seeded once and never overwritten.
7. **The host's `Llm__Family` and `Llm__Variant`,** then the products' suites with `--family` and `--variant`.

## A schema projection is registered twice

In `ModelProfileSource.BuiltInProjections` and in `AddLocalLlm`. One in the second alone works in the harness and
falls back to `passthrough` wherever a source is made without a host, as the tests and `tools/summary-check` do.
