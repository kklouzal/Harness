#!/usr/bin/env python3
"""Writes the golden vectors the C# Audience port is checked against (tests/Harness.Server.Tests/AudienceParityTests.cs).

Usage: python -I scripts/generate-audience-goldens.py MODEL_DIR OUTPUT_JSON

MODEL_DIR is a download of Hugging Face pipecat-ai/audience at the pinned revision (scripts/fetch-audience-model fetches
the graphs, tokenizer and config; the reference runtime is the repository's `runtime/` folder, rc2.1) with onnxruntime
and tokenizers installed for this interpreter. Every line and scene below is synthetic: no production text.
"""
import json
import pathlib
import sys

MODEL_DIR = pathlib.Path(sys.argv[1]).resolve()
OUTPUT = pathlib.Path(sys.argv[2])
sys.path.insert(0, str(MODEL_DIR / "runtime"))

from contracts.schemas.addressee import AddresseeRequest, HistoryLine  # noqa: E402
from contracts.schemas.person_card import PersonCard  # noqa: E402
from harness.addressee.classifier import load_classifier  # noqa: E402
from harness.addressee.features import card_only, line_features, line_input, person_features  # noqa: E402
from harness.addressee.rules import match_signals, name_use, room_words, rules_answer, is_simple, is_opener  # noqa: E402

model = load_classifier(str(MODEL_DIR), threads=1, precision="fp16")

TOKENIZER_TEXTS = [
    "", "a", "Hello there", "a hello  world", "  x", "it's fine, I'd say we'll go", "IT'S LOUD'S",
    '"Nova, hi" Before: "x"', "café café \U0001F600 \U0001D400bc", "a    b\n\nc", "tab\there\r\nnew",
    "x" + " " * 30 + "y", "ends with spaces   ", "|||IP_ADDRESS||| and |||EMAIL_ADDRESS||| <|endoftext|>",
    "literal [CLS] and [SEP] and  [MASK] tokens [unused3]", "numbers 12345 3.14 ٣٤ Ⅷ",
    "“Curly quotes” and ‘single’ — dash…", " nbsp　ideographic sep",
    "Straße İstanbul Kelvin ſlong", "你好世界 こんにちは",
    "emoji \U0001F44D\U0001F3FD family \U0001F468‍\U0001F469‍\U0001F467 flags \U0001F1FA\U0001F1F8",
    "Hangul 각 composed 각", "́leading mark", "repeated aaaaaaaaaaaaaaaaaaaa ababababab",
    " ".join(["word%d" % i for i in range(80)]),
]

NAME_USE = [
    ("Nova", t) for t in [
        "Nova, what time is it?", "Hey Nova what time is it", "what time is it, Nova?", "what time is it Nova",
        "tell Nova I said hi", "Nova's turn", "Nova’s idea", "talking to Nova", "Nova did it", "Nova",
        "nova.", "Hi, Sam, Nova, a word", "Good morning Nova", "Excuse me Nova, quick one", "Like um Nova, can you",
        "Hi, Sam Nova, play something", "the Nova, please", "ask the Nova", "Nova Nova", "novas are bright",
        "supernova", "Nova-7", "NOVA! stop", "so Nova, well", "and Nova", "with Nova", "I was with nova, yes",
        "Oh Nova.", "please nova play", "Nova\nnext line", "xéNova", "é Nova, hi", "_Nova", "Nova_",
        "Nová hi", "Nova²", "Okay. Nova is here", "Right; Nova: listen", "Sir Nova, sir",
    ]
] + [
    ("Dr. Ada", t) for t in ["Dr Ada, what time is it?", "dr. ada help", "ask Dr.Ada now", "Dr., Ada?", "hey dr ada stop it",
                             "Dr Ada's notes", "the doctor said Dr Ada"]
] + [
    ("Nova-7", t) for t in ["nova 7, status", "nova7", "Nova-7 come in", "is Nova 7 there"]
] + [
    ("the Oracle", t) for t in ["Oracle, tell me", "the oracle, tell me", "ask the oracle", "Hey oracle"]
] + [
    ("O'Neil", t) for t in ["O'Neil, hi", "oneil hi", "hey o'neil", "O'Neil's car"]
] + [
    ("Élise", t) for t in ["Élise, hi", "Elise, hi", "hey élise", "lise, hi"]
] + [
    ("Kelvin", t) for t in ["Kelvin, hi", "kelvin, hi"]
] + [("...", "hello ..."), ("Ann", "Ann_2"), ("Ann", "2Ann, hi"), ("Ann", "AnnⅣ hi")]

AGENT_VOICE = [{"key": "role", "value": "AI voice assistant"}, {"key": "presents as", "value": "a voice with no body"},
               {"key": "doing", "value": "listening, answers when spoken to"}]
AGENT_TEXT = [{"key": "role", "value": "AI assistant"}, {"key": "presents as", "value": "a bot in the chat"},
              {"key": "doing", "value": "reading, answers when addressed"}]
HUMANS = [("u-riley", "Riley"), ("u-sam", "Sam Ortiz"), ("u-kat", "dj_kat"), ("u-mo", "Mo (moe_b)"), ("u-lee", "Lee"),
          ("u-ana", "Anaïs"), ("u-zed", "Zed \U0001F3AE"), ("u-bo", "Bo")]

LINES = [
    "Nova, what's the weather?", "Hey Nova play some jazz", "What do you think, Nova?", "tell Nova to stop",
    "Nova's been weird today", "I was talking to Nova earlier", "Stop.", "Yeah.", "Not that one.", "Louder please",
    "Who knows where the keys are?", "Anyone seen my charger?", "Does anybody here want pizza?", "Everyone, listen up",
    "you two should team up", "Hello.", "Who are you?", "Thanks!", "Good morning everyone", "You lied to me.",
    "Riley, can you pass that?", "Sam, Riley, come here", "Hey Sam Ortiz", "ask Riley", "dj_kat, play the next one",
    "I hate this level", "shut up lol", "What time is it?", "is Sam around?", "the voice with no body is listening",
    "can the assistant answer that", "lol", "ok", "Nova Nova Nova", "Like um Nova, can you hum something",
    "Hi, Riley Nova, play the song", "Nova did that already", "so what do we do now", "Which one of you took it?",
    "Can any of you hear me?", "Who's got a light?", "Who's that?", "Mo, you're up", "Anaïs, ta voix",
    "“Nova,” she said", "Nova… whoops", "wait wait wait " * 8 + "Nova, stop", "   Nova,   spaced   out  ",
]

HISTORIES = [
    [],
    [{"speaker": "agent", "to": ["player"], "text": "Sure, playing jazz now. Anything else?"}],
    [{"speaker": "player", "to": ["agent"], "text": "Nova, play jazz"},
     {"speaker": "agent", "to": ["player"], "text": "Playing jazz."}],
    [{"speaker": "u-riley", "to": [], "text": "did you see that"},
     {"speaker": "agent", "to": ["u-riley"], "text": "I did not see it, sorry?"},
     {"speaker": "player", "to": [], "text": "haha"},
     {"speaker": "u-sam", "to": ["agent"], "text": "Nova, what was that?"}],
    [{"speaker": "u-sam", "to": [], "text": "who wants to play?"}],
]


def card(c):
    return PersonCard(id=c["id"], label=c["label"], aliases=c.get("aliases", []), features=c.get("features", []))


def scenes():
    out = []
    for mode, feats in (("voice", AGENT_VOICE), ("text", AGENT_TEXT)):
        for n_humans in (0, 1, 3, 7):
            for h, hist in enumerate(HISTORIES):
                present = [{"id": "agent", "label": "Nova", "features": feats}]
                present += [{"id": i, "label": l} for i, l in HUMANS[:n_humans]]
                ids = {p["id"] for p in present}
                history = [x for x in hist if x["speaker"] in ids | {"player"}]
                history = [dict(x, to=[t for t in x["to"] if t in ids | {"player"} and t != x["speaker"]]) for x in history]
                for k, line in enumerate(LINES):
                    full = mode == "voice" and n_humans == 3 and h == 3
                    if not full and (k + h + n_humans) % 6:  # every line once in full, a spread elsewhere
                        continue
                    out.append({"name": f"{mode}-{n_humans}-{h}-{k}", "text": line, "present": present, "history": history})
    # Labels with aliases and description matches exercise the rules' word and neighbour paths.
    out.append({"name": "aliases", "text": "you in the red hat, a word", "present": [
        {"id": "tomas", "label": "Tomas", "aliases": ["the barkeep"], "features": [{"key": "headwear", "value": "red hat"}]},
        {"id": "wren", "label": "Wren", "features": [{"key": "role", "value": "mercenary"}, {"key": "with", "value": "Tomas"}]}],
        "history": []})
    out.append({"name": "neighbour", "text": "you, talking to the barkeep", "present": out[-1]["present"], "history": []})
    out.append({"name": "hidden", "text": "the hidden one", "present": [
        {"id": "a", "label": "Ann", "features": [{"key": "hair", "value": "hidden"}]},
        {"id": "b", "label": "Bea", "features": [{"key": "hair", "value": "red"}]}], "history": []})
    return out


def answer_json(req):
    a = model.answer(req)
    lp, lu, lg = model.logits(req)
    return {"logits": lp, "unclearLogit": lu, "groupLogit": lg,
            "probabilities": [a.addressed[i] for i in req.ids], "unclear": a.unclear, "toGroup": a.to_group}


def main():
    tok = model.line_tok
    full = type(tok).from_file(str(MODEL_DIR / "tokenizer.json"))
    full.no_truncation()
    full.no_padding()
    tokenizer = []
    for t in TOKENIZER_TEXTS:
        row = {"text": t}
        for name, tk in (("full", full), ("line", model.line_tok), ("card", model.card_tok)):
            e = tk.encode(t)
            row[name] = {"ids": e.ids, "offsets": [list(o) for o in e.offsets]}
        tokenizer.append(row)
    names = [{"name": n, "text": t, "use": name_use(n, t)} for n, t in NAME_USE]
    out_scenes = []
    for s in scenes():
        req = AddresseeRequest(text=s["text"], present=[card(c) for c in s["present"]],
                               history=[HistoryLine(**h) for h in s["history"]])
        per, line = match_signals(req)
        ra = rules_answer(req)
        text, cur_len = line_input(req)
        out_scenes.append({
            **s,
            "cardTexts": [card_only(c) for c in req.present], "lineText": text, "currentLength": cur_len,
            "matchPerson": [list(p) for p in per], "matchLine": list(line), "roomWords": room_words(req.text),
            "simple": is_simple(req.text), "opener": is_opener(req.text),
            "rules": {"addressed": [ra.addressed[i] for i in req.ids], "unclear": ra.unclear, "toGroup": ra.to_group},
            "personFeatures": person_features(req), "lineFeatures": line_features(req),
            "model": answer_json(req),
        })
    OUTPUT.write_text(json.dumps({"release": "rc2.1", "precision": "fp16", "tokenizer": tokenizer, "nameUse": names,
                                  "scenes": out_scenes}, ensure_ascii=False, indent=None, separators=(",", ":")) + "\n")
    print(len(tokenizer), len(names), len(out_scenes))


main()
