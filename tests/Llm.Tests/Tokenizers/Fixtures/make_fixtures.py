"""Builds the SentencePiece fixtures the tokenizer tests read.

Run with Google's `sentencepiece` package (`python -I make_fixtures.py <out-dir>`). It trains two small
byte-pair models on generated text, derives variants of the first by appending protobuf messages
(a repeated message field merges on parse, in the reference and in the C# reader alike), and freezes the
reference's ids for a varied set of inputs. The tests read the files it writes and never run it.

Files written to the output directory:
  bpe.model          trained like the target model: split_by_whitespace false, byte_fallback true,
                     split_digits true, identity normalizer, no dummy prefix
  default.model      trained with the trainer's defaults for whitespace and the dummy prefix
  variants.tsv       variant <TAB> base model <TAB> hex of the protobuf messages appended to that model
  cases.tsv          variant <TAB> base64 of the UTF-8 text <TAB> the reference's ids, space separated
"""
import base64
import os
import random
import sys

import sentencepiece as spm
from sentencepiece import sentencepiece_model_pb2 as pb

OUT = sys.argv[1]
rng = random.Random(20260101)

SYLLABLES = ["ka", "to", "mi", "re", "so", "lan", "ver", "dun", "pol", "ex", "ing", "tion", "er", "al", "un",
             "st", "ch", "th", "qu", "or", "an", "ble", "ment", "ous", "ly", "ize", "con", "pre", "dis", "str"]


def word():
    return "".join(rng.choice(SYLLABLES) for _ in range(rng.choice([1, 1, 2, 2, 3, 4])))


VOCAB = [word() for _ in range(700)]
ZIPF = [1.0 / (i + 1) for i in range(len(VOCAB))]
EXTRAS = ["café", "naïve", "Zürich", "日本語", "漢字", "한국어", "Привет", "мир", "مرحبا", "😀", "🚀", "<tool>", "<|\"|>"]


def sentence():
    parts = []
    for _ in range(rng.randrange(3, 14)):
        r = rng.random()
        if r < 0.04:
            parts.append(str(rng.randrange(0, 100000)))
        elif r < 0.07:
            parts.append(rng.choice(EXTRAS))
        elif r < 0.09:
            parts.append(rng.choice(["{", "}", "(", ")", "[", "]", ";", "=>", "==", "//", "\"", "'"]))
        else:
            parts.append(rng.choices(VOCAB, ZIPF)[0])
    sep = rng.choice([" ", " ", " ", " ", "  ", "   ", "\t"])
    text = sep.join(parts)
    return text + rng.choice([".", ",", "!", "?", ";", ":", ""]) + rng.choice(["\n", "\n", "\n\n", "\n    ", "\r\n"])


corpus = os.path.join(OUT, "training.txt")
with open(corpus, "w", encoding="utf-8") as f:
    for _ in range(40000):
        f.write(sentence().replace("\r", "").replace("\n", " ").strip() + "\n")


def train(prefix, vocab, **kw):
    spm.SentencePieceTrainer.train(
        input=corpus, model_prefix=os.path.join(OUT, prefix), vocab_size=vocab, model_type="bpe",
        pad_id=0, eos_id=1, bos_id=2, unk_id=3, character_coverage=1.0, hard_vocab_limit=False,
        minloglevel=2, **kw)


train("bpe", 3000, split_by_whitespace=False, byte_fallback=True, split_digits=True,
      normalization_rule_name="identity", add_dummy_prefix=False, remove_extra_whitespaces=False,
      allow_whitespace_only_pieces=True, user_defined_symbols=["<tool>", "<|\"|>", "<tool_call|>"])
train("default", 800, normalization_rule_name="identity")
os.remove(corpus)
os.remove(os.path.join(OUT, "bpe.vocab"))
os.remove(os.path.join(OUT, "default.vocab"))

base = open(os.path.join(OUT, "bpe.model"), "rb").read()
default = open(os.path.join(OUT, "default.model"), "rb").read()


def varint(n):
    out = bytearray()
    while True:
        b = n & 0x7F
        n >>= 7
        out.append(b | (0x80 if n else 0))
        if not n:
            return bytes(out)


def message(field, body):
    return varint((field << 3) | 2) + varint(len(body)) + body


def tag_varint(field, value):
    return varint(field << 3) + varint(value)


def piece(text, score, kind):
    body = message(1, text.encode()) + bytes([(2 << 3) | 5]) + __import__("struct").pack("<f", score) + tag_varint(3, kind)
    return message(1, body)


def trainer(*fields):
    return message(2, b"".join(fields))


def normalizer(*fields):
    return message(3, b"".join(fields))


# Pieces that merge from characters the vocabulary has but are themselves absent from it; typed unused,
# so the merge happens and is then undone.
_known = {_p.piece for _p in pb.ModelProto.FromString(base).pieces}
UNUSED = [t for t in ["at", "ok", "kt", "tk", "ot", "ko", "an", "re"] if t not in _known and t[0] in _known and t[1] in _known][:3]
assert len(UNUSED) == 3, UNUSED

# Variants are the base model with messages appended.
VARIANTS = {
    "bpe": base,
    "default": default,
    "prefix": base + normalizer(tag_varint(3, 1), tag_varint(4, 1)),
    "suffix": base + normalizer(tag_varint(3, 1), tag_varint(4, 1)) + trainer(tag_varint(24, 1)),
    "suffix-keep": base + normalizer(tag_varint(3, 1)) + trainer(tag_varint(24, 1)),
    "collapse-only": base + normalizer(tag_varint(3, 0), tag_varint(4, 1)),
    "no-escape": base + normalizer(tag_varint(3, 1), tag_varint(4, 1), tag_varint(5, 0)),
    "no-escape-keep": base + normalizer(tag_varint(5, 0)),
    "unused": base + b"".join(piece(t, 100.0 - i, 5) for i, t in enumerate(UNUSED)),
    "user-defined": base + piece("<call>", 0.0, 4) + piece("<call>x", 0.0, 4) + piece("a b", 0.0, 4)
                    + piece("<call>y", 10.0, 1) + piece("y<call>", 10.0, 1),
    # Normal pieces that build up to the text of a byte piece and of a control piece.
    "reserved-chain": base + b"".join(piece(t, 20.0 - i, 1) for i, t in enumerate(
        ["<0", "<0x", "<0x4", "<0x41", "<p", "<pa", "<pad"])),
}
BASES = {"default": "default"}
APPENDED = {name: (BASES.get(name, "bpe"), data[len(default if name == "default" else base):].hex())
            for name, data in VARIANTS.items() if name not in ("bpe", "default")}

TEXTS = [
    "", " ", "  ", "\n", "\t", "a", " a", "  a", "a ", "a  ", "a   b", " \t\n ", "　x　",
    "the  the   the    the", "\t\tindent\n\t\t\tmore\n", "line1\r\nline2\r\n", "\n\n\n\n",
    "1234567890 3.14159 0xFF 1,000,000 2026-12-02", "9" * 40, "1 2 3 4 5",
    "tokenizer tionment konator lanver  duning  strchex",
    "kato mire solan verdun  polex  inger tional  erst chth quor",
    "\U0001F600\U0001F603 \U0001F9D1‍\U0001F4BB \U0001F1EA\U0001F1F8 \U00010348 \U0001D11E \U0010FFFF",
    "日本語のテキスト 中文文本 한국어",
    "مرحبا بالعالم שלום",
    "café naïve façade Zürich São Paulo Ångström é ä",
    "".join(chr(i) for i in range(0, 32)), "".join(chr(i) for i in range(32, 127)),
    "".join(chr(i) for i in range(127, 256)), "\x00 text \x7f \x80 \x9f", "​‌‍﻿",
    "<tool>a<|\"|>b<|\"|><tool_call|>", "x<tool>", "<tool><tool>", "<bos><eos><pad><unk>", "<0x41> <0x00>",
    "<call>x <call> <callx a b a  b ab", "<call>y y<call> <call>yy y<call>y",
    "<0x41> <pad> <0x41>x<pad>", "<0x4 <pa <0x4> <pad", " ".join(UNUSED), "".join(UNUSED), "ka" + UNUSED[0] + "to" + UNUSED[1] + UNUSED[2] + "mi",
    "{\"a\":1,\"b\":[1,2,3],\"c\":{\"d\":\"e\\n\"}}", "https://example.com/a/b?c=d&e=f#g",
    "▁▁ literal ▁ blocks ▁the", " leading and trailing spaces ", "   many   inner    spaces   ",
    "x" * 300, " " * 50, "a" + " " * 40 + "b", "\n".join(["  tokenizer"] * 20),
]
for _ in range(30):
    TEXTS.append(sentence() * rng.randrange(1, 4))

with open(os.path.join(OUT, "cases.tsv"), "w", encoding="utf-8") as out:
    for name, model_bytes in VARIANTS.items():
        sp = spm.SentencePieceProcessor(model_proto=model_bytes)
        for text in TEXTS:
            ids = sp.encode(text)
            out.write("%s\t%s\t%s\n" % (name, base64.b64encode(text.encode("utf-8")).decode(), " ".join(map(str, ids))))

with open(os.path.join(OUT, "variants.tsv"), "w", encoding="utf-8") as out:
    for name, (basename, appended) in APPENDED.items():
        out.write("%s\t%s\t%s\n" % (name, basename, appended))
