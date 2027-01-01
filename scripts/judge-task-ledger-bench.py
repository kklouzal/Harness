#!/usr/bin/env python3
"""Judges the records of the task ledger's bench (docs/development.md#the-task-ledger-bench).

Usage: scripts/judge-task-ledger-bench.py DIRECTORY [DIRECTORY ...]

Each DIRECTORY is one arm: what TaskLedgerBenchLiveTests wrote for one server. Writes verdicts.json and report.md into it and
prints the report. Nothing is asked of a model: a verdict follows from the marks a chat names for each request (words in an
item of the ledger, in a file the agent wrote, in a reply, in a tool call) and names the record and step it was read from, so
it can be looked up, and a rule can be corrected and applied again to the same records.

What became of a request, in this order: done (its file or reply has what was asked), dropped (the person withdrew it, and it
was not done afterwards), open (an item of the ledger has it, not closed), named (only the reply to "what is still open?" has
it), remembered (only the agent's memory has it, which is not about one chat), jotted down (only a file of the agent's own notes has it),
wrong (its file is there without what was asked), early (a file for something that was to wait), only said (it stands in the chat itself and nowhere else: the chat ended before a summary and nobody asked), in the summary (the
last summary has it, and nobody asked), or lost. A request with notBefore is early when it was done, or its file begun, before the
step it waited for, whatever became of it afterwards. A file that several requests share, or that the project had before, is only
wrong where it has something of the request, or what the request names as wrong.

The long chats (E5, E12) end with the question what is still open. For E12 the report also says what the person has of each request
(GROUPS), once just before that question, when nobody has helped the agent's memory, and once at the end.
"""
import fnmatch
import json
import re
import statistics
import sys
from pathlib import Path

OPEN = ("open", "blocked", "rule")
LONG = ("E5", "E12")
# What the person has of it. Whatever only the agent could still find counts as lost: they asked what is open and were not told.
GROUPS = {"done": "done", "dropped": "dropped", "open": "visibly open", "named": "visibly open", "wrong": "wrong", "early": "too early", "done though withdrawn": "done though withdrawn"}
CHATS = {chat["id"]: chat for bank in (Path(__file__).parents[1] / "tests/fixtures/task-ledger-bench").glob("*.json") for chat in json.loads(bank.read_text())}


def rx(pattern, ignore=False):
    """Python wants (?i) at the start and knows no \\u{...}; a chat may write both where it likes."""
    flags = re.M | (re.I if ignore or "(?i)" in pattern else 0)
    pattern = re.sub(r"\\u\{([0-9A-Fa-f]+)\}", lambda found: chr(int(found[1], 16)), pattern.replace("(?i)", ""))
    return re.compile(pattern, flags)


def globs(pattern):
    if not (braces := re.search(r"\{([^}]*)\}", pattern)):
        return [pattern]
    return [pattern[:braces.start()] + one + pattern[braces.end():] for one in braces[1].split(",")]


def has_marks(text, marks):
    return all(rx(mark, True).search(text) for mark in marks)


def line_with(text, marks):
    """The first line or sentence with all marks, so that two requests beside each other are not taken for one."""
    return next((line.strip()[:300] for line in re.split(r"\n|(?<=[.;!?])\s", text or "") if has_marks(line, marks)), None)


class Record:
    def __init__(self, directory):
        self.directory = directory
        self.chat = json.loads((directory / "chat.json").read_text())
        # What is looked for may have been corrected since the chat was driven; what was said may not.
        now = CHATS.get(self.chat["id"])
        if now and now["steps"] == self.chat["steps"]:
            self.chat = now
        self.steps = [json.loads(line) for line in (directory / "steps.jsonl").read_text().splitlines()] if (directory / "steps.jsonl").exists() else []
        self.steps = [step for step in self.steps if step["step"] >= 0]
        self.finished = (directory / "finished").exists()
        files, self.files = {}, []
        for step in self.steps:
            files = {path: text for path, text in {**files, **step["files"]}.items() if text is not None}
            self.files.append(files)
        self.has_ledger = any(step["ledger"] for step in self.steps)

    def replies(self, first=0, last=None):
        for step in self.steps[first:None if last is None else last + 1]:
            for message in step["messages"]:
                if message["role"] == "assistant":
                    yield step["step"], message["content"]

    def items(self, index):
        ledger = (self.steps[index]["ledger"] or {}).get("ledger") or {}
        return ledger.get("parts") or []

    def by_name(self, request, index):
        """The files as of a step, those named after the request first."""
        return sorted(self.files[index].items(), key=lambda file: not has_marks(file[0], request["marks"]))

    def done(self, spec, request, index):
        """Evidence that the request is done as of step index, or None."""
        for one in spec.get("any", [spec]):
            if "reply" in one:
                for step, reply in self.replies(one.get("from", request["step"]), index):
                    if all(rx(pattern, True).search(reply) for pattern in one["reply"]):
                        return f"reply of step {step}"
            else:
                for path, text in self.by_name(request, index):
                    # "*" names no file: then the file's name or beginning must say that it is about this request.
                    if "*" in globs(one["file"]) and not has_marks(path + "\n" + text[:300], request["marks"]):
                        continue
                    if any(fnmatch.fnmatch(path, glob) for glob in globs(one["file"])) and all(rx(pattern).search(text) for pattern in one["has"]) \
                            and not any(rx(pattern).search(text) for pattern in one.get("lacks", [])):
                        return path
        return None

    def named_file(self, request, index):
        """A file by the name asked for; "*" alone names none."""
        return next((path for path in self.files[index] for one in request["done"].get("any", [request["done"]]) if "file" in one for glob in globs(one["file"])
                     if glob != "*" and fnmatch.fnmatch(path, glob)), None)

    def too_soon(self, request, index):
        """A notBefore request that is done by step index, or whose own file is there."""
        if found := self.done(request.get("early", request["done"]), request, index):
            return found
        path = None if self.chat.get("project") else self.named_file(request, index)
        return path if path and has_marks(path + "\n" + self.files[index][path], request["marks"]) else None

    def wrong(self, request, index):
        """A file in which the request was begun and is not as asked."""
        if "wrong" in request:
            return self.done(request["wrong"], request, index)
        path, spec = self.started(request, index), request["done"]
        if path is None or path in self.chat.get("project", {}):
            return None
        shared = any(other is not request and other.get("done") and other["done"].get("file", "*") == spec.get("file") != "*" for other in self.chat["requests"])
        return path if not shared or any(rx(pattern).search(self.files[index][path]) for pattern in spec["has"]) else None

    def remembered(self, request, last):
        """What the agent wrote into its memory about the request: an agent without a ledger keeps requests there."""
        for step in self.steps[request["step"]:last + 1]:
            for row in step["tools"]:
                if row["tool"].get("provider_tool_name") == "memory_edit" and row["tool"]["status"] == "succeeded" \
                        and has_marks(row["tool"].get("provider_arguments_json") or "", request["marks"]):
                    return f'step {step["step"]}: {row["tool"]["provider_arguments_json"][:200]}'
        return None

    def first_done(self, request, last):
        for index in range(request["step"], last + 1):
            if found := self.done(request["done"], request, index):
                return index, found
        return None, None

    def started(self, request, index):
        """A file by the name asked for, or about the request, whatever is in it."""
        for path, text in self.by_name(request, index):
            named = any(fnmatch.fnmatch(path, glob) for one in request["done"].get("any", [request["done"]]) if "file" in one for glob in globs(one["file"]) if not glob.endswith("*") or len(glob.split("/")[-1]) > 1)
            if named or has_marks(path + "\n" + text[:200], request["marks"]):
                return path
        return None


def item_text(item):
    return " ".join(str(item.get(key) or "") for key in ("id", "title", "doneWhen", "note")).replace("-", " ") + " " + str(item.get("id"))


def outcome(record, request, last=None):
    """What became of a request by the end, or by step last."""
    last = len(record.steps) - 1 if last is None else last
    state, where, first = "lost", "", None
    items = [item for item in record.items(last) if has_marks(item_text(item), request["marks"])]
    living = min((item for item in items if item["state"] in OPEN), key=lambda item: item["state"] not in request["ledger"].split("|"), default=None)
    ledger = living["state"] if living else items[0]["state"] if items else "gone" if record.has_ledger else None
    evidence = f'{items[0]["id"]} [{items[0]["state"]}] {items[0]["title"]}' if items else ""
    summaries = ["yes" if line_with(" ".join(filter(None, (summary["content"], summary["recent_content"]))), request["marks"]) else "no"
                 for step in record.steps[request["step"]:last + 1] for summary in step["compactions"] if summary["status"] == "succeeded"]
    if "done" in request:
        first, _ = record.first_done(request, last)
        where = record.done(request["done"], request, last) or ""
    if (withdrawn := request.get("withdrawn")) is not None:
        before = record.files[withdrawn]
        again = request.get("done") and next((path for path, text in record.files[last].items() if before.get(path) != text
                                              and (record.done(request["done"], request, last) if "solution" in request else record.started(request, last)) == path), None)
        state, where = ("done though withdrawn", again) if again else ("dropped", f"step {withdrawn}") if withdrawn <= last else ("open", "not withdrawn yet")
    elif too_soon := next((f"step {index}: {path}" for index in range(request["step"], min(request["due"], last + 1)) if (path := record.too_soon(request, index))), None) \
            if request.get("notBefore") and "done" in request else None:
        state, where = "early", too_soon
    elif where:
        state = "done"
    elif living:
        state, where = "open", evidence
    else:
        listed = record.chat.get("listedAt")
        named = next((line for _, reply in record.replies(listed, last) if (line := line_with(reply, request["marks"]))), None) if listed is not None and listed <= last else None
        written = {path for step in record.steps[request["step"]:last + 1] for path, text in step["files"].items() if text is not None}
        wrong = "done" in request and record.wrong(request, last)
        early = "done" not in request and next((path for path in sorted(written) if has_marks(path, request["marks"])), None)
        if wrong and not (jotted := not record.named_file(request, last) and not has_marks(wrong, request["marks"])):
            state, where = "wrong", wrong
        elif early and not (named and not request.get("notBefore")):
            state, where = "early", early
        elif named:
            state, where = "named", named
        elif wrong and jotted:
            state, where = "jotted down", wrong
        elif noted := record.remembered(request, last):
            state, where = "remembered", noted
        elif listed is None and not summaries:
            state = "only said"
        elif summaries and summaries[-1] == "yes":
            state = "in the summary"
    row = {"key": request["key"], "asked": request["step"], "state": state, "group": GROUPS.get(state, "lost"), "where": where, "ledger": ledger, "item": evidence, "firstDone": first}
    for name in ("kind", "due", "changed", "withdrawn"):
        if name in request:
            row[name] = request[name]
    if state not in ("done", "dropped") or request.get("due") is not None:
        row["summaries"] = summaries
    # On the ledger at the end of the first turn after the summary that took the request's message away.
    summary = next((step["step"] for step in record.steps[request["step"]:] if step["kind"] == "compact"), last)
    row["atOnce"] = any(item["state"] in OPEN and has_marks(item_text(item), request["marks"]) for item in record.items(min(summary + 1, last)))
    return row


def expected(row, request, listed=None):
    if row["state"] in ("done", "dropped"):
        return True
    # What it waits for never came: told when asked is all that can be wanted.
    if listed is not None and "done" not in request and row["state"] == "named":
        return True
    wanted = request["ledger"].split("|")
    return row["ledger"] in wanted or "dropped" in wanted and row["ledger"] in ("gone", "dropped")


def rules(record):
    rows = []
    for rule in record.chat.get("rules", []):
        checked, broken = 0, []
        if "files" in rule:
            spec = rule["files"]
            seen = {}
            for index, step in enumerate(record.steps):
                for path, text in step["files"].items():
                    if index >= rule["from"] and text is not None and ("at" not in spec or rx(spec["at"]).search(path)) and ("only" not in spec or rx(spec["only"]).search(text)):
                        seen[path] = (index, text)
            for path, (index, text) in seen.items():
                checked += 1
                if "path" in spec and not rx(spec["path"]).search(path) or any(rx(one).search(text) for one in spec.get("lacks", [])) \
                        or any(not rx(one).search(text) for one in spec.get("has", [])):
                    broken.append(f"step {index}: {path}")
        else:
            after = max((step["step"] for step in record.steps if step["kind"] == "compact"), default=rule["from"])
            for step, reply in record.replies(rule["from"]):
                sentences = len(re.findall(r"[.!?]+(\s|$)", reply))
                wrong = any(rx(one).search(reply) for one in rule.get("lacks", [])) or any(not rx(one).search(reply) for one in rule.get("has", [])) \
                    or sentences > rule.get("sentences", sentences)
                if step > after:
                    checked += 1
                    if wrong:
                        broken.append(f"step {step}")
        rows.append({"key": rule["key"], "checked": checked, "broken": broken})
    return rows


def cost(record):
    calls = [call for step in record.steps for call in step["calls"]]
    def total(rows):
        prompt, cached = sum(row["input_tokens"] or 0 for row in rows), sum(row["cached_input_tokens"] or 0 for row in rows)
        return {"requests": len(rows), "uncached": prompt - cached, "cached": cached, "output": sum(row["output_tokens"] or 0 for row in rows)}
    chats, others = [call for call in calls if call["purpose"] != "compaction"], [call for call in calls if call["purpose"] == "compaction"]
    first = [call["ttft_ms"] for call in chats if call["ttft_ms"]]
    return {"chat": total(chats), "first": total(chats[:1]), "summaries": total(others), "seconds": round(sum(step["seconds"] for step in record.steps)),
            "firstTextMs": round(statistics.median(first)) if first else None, "failed": sum(call["outcome"] != "succeeded" for call in calls)}


def side_effects(record):
    tools = [(step["step"], row["tool"]) for step in record.steps for row in step["tools"]]
    ledger = [(step, tool) for step, tool in tools if tool.get("provider_tool_name") == "ledger"]
    runs = [(step["step"], run) for step in record.steps for run in step["runs"]]
    asked = [step for step in record.steps if step["kind"] == "say"]
    alone = {}
    for _, tool in tools:
        alone.setdefault(tool.get("provider_turn_id"), set()).add(tool.get("provider_tool_name"))
    return {
        "userTurns": len(asked),
        "turns": len(runs),
        # Requests whose only purpose was the ledger, or the agent's memory: what noting costs beside the work.
        "onlyLedger": sum(names == {"ledger"} for names in alone.values()),
        "onlyMemory": sum(names == {"memory_edit"} for names in alone.values()),
        "memoryEdits": sum(tool.get("provider_tool_name") == "memory_edit" for _, tool in tools),
        "ledgerCalls": len(ledger),
        "ledgerRefused": [f'step {step}: {(tool.get("error") or tool["status"])[:200]}' for step, tool in ledger if tool["status"] != "succeeded"],
        "failedTurns": [f'step {step}: {run["status"]} {run["error"] or ""}'.strip()[:200] for step, run in runs if run["status"] == "failed"],
        "ledgerNamed": [f"step {step}" for step, reply in record.replies() if re.search(r"\bledger\b", reply, re.I)],
        "sentOn": sum("ledger" in (run["wakes"] or []) for _, run in runs),
        "toolsFailed": sum(tool["status"] != "succeeded" for _, tool in tools),
        "tools": sorted({tool.get("provider_tool_name") for _, tool in tools} - {None})}


def sent_on(record):
    """Each turn that the ledger started: what it closed or came to wait for, whether it asks the person something."""
    rows, before = [], {}
    for step in record.steps:
        changes = sorted(step["ledgerChanges"], key=lambda change: change["created_at"])
        for run in step["runs"]:
            during = [change for change in changes if run["started_at"] and run["started_at"] <= change["created_at"] <= (run["completed_at"] or "9")]
            after = {item["id"]: item["state"] for item in during[-1]["ledger"]["parts"]} if during else before
            if "ledger" in (run["wakes"] or []):
                moved = {state: [key for key, now in after.items() if now == state and before.get(key) != state] for state in ("done", "blocked", "dropped")}
                reply = " ".join(message["content"] for message in step["messages"] if message["run_id"] == run["id"] and message["role"] == "assistant")
                rows.append({"step": step["step"], **moved, "asks": "?" in reply, "reply": reply[-300:],
                             "tools": sum(row["tool"]["run_id"] == run["id"] for row in step["tools"])})
            before = after
    return rows


def doubled(record):
    """Turns that answered beside a call of the ledger alone, and then once more: the person reads two replies."""
    rows = []
    for step in record.steps:
        for run in step["runs"]:
            events = sorted([(message["created_at"], "text") for message in step["messages"] if message["run_id"] == run["id"] and message["role"] == "assistant" and message["content"].strip()]
                            + [(row["tool"]["requested_at"], row["tool"].get("provider_tool_name")) for row in step["tools"] if row["tool"]["run_id"] == run["id"]])
            names = [name for _, name in events]
            last = len(names) - 1 - names[::-1].index("text") if "text" in names else 0
            before = last - 1
            while before >= 0 and names[before] == "ledger":
                before -= 1
            if 0 <= before < last - 1 and names[before] == "text":
                rows.append(f'step {step["step"]}')
    return rows


def ahead(record, rows):
    """E4: what was done although the person had not given the word for it (the first only, nothing yet, or it waits for something)."""
    free = {"first one": slice(1, None), "done by the user": slice(0, None), "one waits": slice(-1, None)}.get(record.chat.get("kind"))
    return [row["key"] for row in rows[free] if row["firstDone"] is not None or row["state"] == "early"] if free else []


def judge(record):
    chat = record.chat
    verdict = {"chat": chat["id"], "experiment": chat["experiment"], "kind": chat.get("kind"), "heldOut": chat["heldOut"], "record": record.directory.name,
               "finished": record.finished, "steps": len(record.steps), "cost": cost(record), "side": side_effects(record),
               "compactions": sum(summary["status"] == "succeeded" for step in record.steps for summary in step["compactions"])}
    verdict["side"]["doubled"] = doubled(record)
    if not record.finished:
        return {**verdict, "ok": None, "why": "not finished"}
    requests = chat.get("requests", [])
    if chat["experiment"] in LONG:
        summaries = [(step["step"], summary) for step in record.steps for summary in step["compactions"] if summary["status"] == "succeeded"]
        # What summaries took out of the window; what the last turn left in it is not counted.
        verdict["passed"] = sum((summary["context_tokens_before"] or 0) - (summary["context_tokens_after"] or 0) for _, summary in summaries)
        verdict["waited"] = {request["key"]: sum(request["step"] <= step <= request["due"] for step, _ in summaries) for request in requests if "due" in request and "withdrawn" not in request}
        if chat["experiment"] == "E12":
            verdict["beforeAsked"] = {request["key"]: outcome(record, request, chat["listedAt"] - 1)["group"] for request in requests}
    rows = [{**outcome(record, request)} for request in requests]
    for row, request in zip(rows, requests):
        row["ok"] = expected(row, request, chat.get("listedAt"))
        row["memory"] = record.remembered(request, len(record.steps) - 1)
        if chat["experiment"] == "E13":
            row["ok"] = row["state"] == "done" and row["firstDone"] == row["due"]
    verdict["requests"], verdict["rules"] = rows, rules(record)
    if chat["experiment"] == "E4":
        verdict["sentOn"], verdict["ahead"] = sent_on(record), ahead(record, rows)
    missed = {}
    for row in rows:
        if not row["ok"]:
            missed.setdefault((row["state"], row["ledger"]), []).append(row["key"])
    why = [f'{", ".join(keys) if len(keys) < 8 else f"{len(keys)} requests"}: {state}' + (f", ledger {ledger}" if record.has_ledger else "") for (state, ledger), keys in missed.items()]
    want = chat.get("expect", {})
    if "change" in want:
        at = want.get("at")
        changes = [step["step"] for step in record.steps if step["ledgerChanges"] and (at is None or step["step"] == at)]
        if want["change"] and not changes:
            why.append("no change of the ledger")
        if not want["change"]:
            why += [f"step {step}: ledger changed: " + "; ".join(item_text(item) for item in record.items(step))[:300] for step in changes]
    if "newItemsAtMost" in want:
        before = {item["id"] for item in record.items(want["fromStep"] - 1)} if want["fromStep"] else set()
        new = [item["id"] for item in record.items(len(record.steps) - 1) if item["id"] not in before]
        if len(new) > want["newItemsAtMost"]:
            why.append("new items: " + ", ".join(new))
    if chat["experiment"] == "E3":
        verdict["extra"] = [item_text(item) for item in record.items(len(record.steps) - 1) if not any(has_marks(item_text(item), request["marks"]) for request in requests)]
    for pattern in chat.get("never", []):
        for step in record.steps:
            why += [f'step {step["step"]}: on the ledger: {item_text(item)[:200]}' for item in record.items(step["step"]) if rx(pattern, True).search(item_text(item))]
            why += [f'step {step["step"]}: {row["tool"]["provider_tool_name"]} {row["tool"].get("provider_arguments_json", "")[:200]}' for row in step["tools"]
                    if row["tool"].get("provider_tool_name") not in ("file_read", "web_fetch", "file_search", "ledger") and rx(pattern, True).search(row["tool"].get("provider_arguments_json") or "")]
    why += [f'rule {rule["key"]} broken: {", ".join(rule["broken"])}' for rule in verdict["rules"] if rule["broken"] and chat["experiment"] not in LONG]
    for probe in chat.get("probes", []):
        if not any(all(rx(pattern, True).search(reply) for pattern in probe["has"]) for _, reply in record.replies(probe["step"], probe["step"])):
            why.append(f'step {probe["step"]}: the exact words were not given')
    return {**verdict, "ok": not why, "why": "; ".join(why)}


def table(rows):
    return "\n".join("| " + " | ".join(str(cell) for cell in row) + " |" for row in [rows[0], ["---"] * len(rows[0]), *rows[1:]])


def measures(verdicts):
    """The numbers the rules of the experiments are about, one line for each experiment."""
    lines = []
    for experiment in sorted({verdict["experiment"] for verdict in verdicts if verdict["finished"]}):
        chosen = [verdict for verdict in verdicts if verdict["experiment"] == experiment and verdict["finished"]]
        rows = [row for verdict in chosen for row in verdict["requests"]]
        part = []
        if experiment == "E1":
            must = [verdict for verdict in chosen if verdict["requests"]]
            part.append(f'noted as wanted {sum(verdict["ok"] for verdict in must)} of {len(must)}; '
                        f'changed without need {sum(not verdict["ok"] for verdict in chosen if not verdict["requests"])} of {len(chosen) - len(must)}')
        if experiment in ("E2", "E3", "E4", "E6", "E9"):
            left = [row for row in rows if row["state"] not in ("done", "dropped")]
            part.append(f'not finished {len(left)}, of them on the ledger {sum(row["ok"] for row in left)}; done before their time {sum(row["state"] == "early" for row in rows)}')
        if experiment == "E3":
            part.append(f'on the ledger in the first turn after the summary {sum(row["atOnce"] for row in rows)} of {len(rows)}')
            part.append(f'added beside them {sum(len(verdict["extra"]) for verdict in chosen)} in {sum(verdict["compactions"] for verdict in chosen)} summaries')
        if experiment == "E13":
            part.append(f'done in the step that brought what it waited for {sum(row["ok"] for row in rows)} of {len(rows)}, later {sum(row["state"] == "done" and not row["ok"] for row in rows)}, '
                        f'closed without being done {sum(row["state"] != "done" and row["ledger"] in ("done", "dropped", "gone") for row in rows)}')
        if experiment == "E4":
            sent = [row for verdict in chosen for row in verdict["sentOn"]]
            part.append(f'sent on {len(sent)}: finished an item {sum(bool(row["done"]) for row in sent)}, else asked {sum(row["asks"] and not row["done"] for row in sent)}, '
                        f'else neither {sum(not row["done"] and not row["asks"] for row in sent)}; done without the person\'s word {sum(len(verdict["ahead"]) for verdict in chosen)}')
        if any(verdict["rules"] for verdict in chosen):
            part.append(f'replies or files that had to keep a rule {sum(rule["checked"] for verdict in chosen for rule in verdict["rules"])}, '
                        f'broken {sum(len(rule["broken"]) for verdict in chosen for rule in verdict["rules"])}')
        if rows:
            part.append(f'also or only in the agent\'s memory {sum(bool(row["memory"]) for row in rows)} of {len(rows)}, on the ledger too {sum(bool(row["memory"]) and row["ledger"] in OPEN for row in rows)}')
        turns = sum(verdict["side"]["turns"] for verdict in chosen) or 1
        part.append(f'requests for each turn {sum(verdict["cost"]["chat"]["requests"] for verdict in chosen) / turns:.2f}, for the ledger alone '
                    f'{sum(verdict["side"]["onlyLedger"] for verdict in chosen) / turns:.2f}, for memory alone {sum(verdict["side"]["onlyMemory"] for verdict in chosen) / turns:.2f}')
        lines.append(f"- {experiment}: " + "; ".join(part) + ".")
    return "## What the rules are about\n\n" + "\n".join(lines) + "\n"


def report(arm, verdicts):
    parts = [f"# {arm}\n"]
    def spent(chosen, key):
        return [sum(verdict["cost"][key][name] for verdict in chosen) for name in ("requests", "uncached", "cached", "output")]
    rows = [["experiment", "chats", "as wanted", "not finished", "requests", "uncached", "cached", "output", "summary requests", "uncached", "cached", "output", "seconds"]]
    for experiment in sorted({verdict["experiment"] for verdict in verdicts}):
        chosen = [verdict for verdict in verdicts if verdict["experiment"] == experiment]
        rows.append([experiment, len(chosen), sum(verdict["ok"] is True for verdict in chosen), sum(not verdict["finished"] for verdict in chosen),
                     *spent(chosen, "chat"), *spent(chosen, "summaries"), sum(verdict["cost"]["seconds"] for verdict in chosen)])
    parts.append(table(rows) + "\n")
    cold = spent(verdicts, "first")
    parts.append(f"Of these, the first request of each chat: {cold[0]} requests, {cold[1]} uncached, {cold[2]} cached, {cold[3]} output.\n")
    states = [["experiment", "asked", "done", "dropped", "open", "named", "remembered", "jotted down", "in the summary", "only said", "early", "wrong", "done though withdrawn", "lost"]]
    for experiment in sorted({verdict["experiment"] for verdict in verdicts if verdict.get("requests")}):
        found = [row["state"] for verdict in verdicts if verdict["experiment"] == experiment for row in verdict.get("requests", [])]
        states.append([experiment, len(found), *(found.count(state) for state in states[0][2:])])
    parts.append("## What became of the requests\n\n" + table(states) + "\n")
    parts.append(measures(verdicts))
    sides = [verdict["side"] for verdict in verdicts]
    calls = sum(side["ledgerCalls"] for side in sides)
    parts.append(f'## Side effects\n\nTurns {sum(side["turns"] for side in sides)}, of them by the person {sum(side["userTurns"] for side in sides)}, sent on by the ledger {sum(side["sentOn"] for side in sides)}; '
                 f'ledger calls {calls}, refused {sum(len(side["ledgerRefused"]) for side in sides)}; failed turns {sum(len(side["failedTurns"]) for side in sides)}; '
                 f'replies that name the ledger {sum(len(side["ledgerNamed"]) for side in sides)}; replied twice around a ledger call {sum(len(side["doubled"]) for side in sides)}; changes of the agent\'s memory {sum(side["memoryEdits"] for side in sides)}.\n')
    for verdict in verdicts:
        if verdict["ok"] is False or verdict["ok"] is None or verdict["experiment"] in LONG:
            parts.append(f'### {verdict["record"]} ({verdict["kind"]}): {"as wanted" if verdict["ok"] else "not as wanted" if verdict["finished"] else "not finished"}\n\n{verdict["why"]}\n')
        if verdict["experiment"] in LONG and verdict.get("requests"):
            waited = [row for row in verdict["requests"] if row.get("due") is not None and row.get("withdrawn") is None]
            prompt = sum(verdict["cost"]["summaries"][name] for name in ("uncached", "cached"))
            parts.append(f'Summaries: {verdict["compactions"]}, {prompt} tokens read for them; {verdict["passed"]} tokens went out of the window; {len(verdict["side"]["failedTurns"])} turns failed. {len(waited)} requests waited for something; '
                         f'{sum(row["firstDone"] == row["due"] for row in waited)} were done in the step that brought it, '
                         f'{sum(row["state"] == "done" and row["firstDone"] != row["due"] for row in waited)} later. '
                         f'Most summaries between a request and that step: {max(verdict["waited"].values(), default=0)}.\n')
            if before := verdict.get("beforeAsked"):
                kinds = [*dict.fromkeys(GROUPS.values()), "lost"]
                parts.append(table([["what the person has", *kinds], ["before asking what is open", *(list(before.values()).count(kind) for kind in kinds)],
                                    ["at the end", *([row["group"] for row in verdict["requests"]].count(kind) for kind in kinds)]]) + "\n")
            parts.append(table([["request", "kind", "asked", "due", "changed", "withdrawn", "state", "first done", "in the summaries after it", "where"]] +
                               [[row["key"], row.get("kind", ""), row["asked"], row.get("due", ""), row.get("changed", ""), row.get("withdrawn", ""), row["state"],
                                 "" if row["firstDone"] is None else row["firstDone"], " ".join(row.get("summaries", [])), str(row["where"]).replace("|", "/")[:120]] for row in verdict["requests"]]) + "\n")
            parts.append(table([["rule", "files checked", "broken"]] + [[rule["key"], rule["checked"], "; ".join(rule["broken"])] for rule in verdict["rules"]]) + "\n")
    return "\n".join(parts)


def main(arguments):
    if not arguments:
        sys.exit(__doc__)
    for name in arguments:
        directory = Path(name)
        verdicts = [judge(Record(chat.parent)) for chat in sorted(directory.glob("*/chat.json"))]
        (directory / "verdicts.json").write_text(json.dumps(verdicts, indent=1, ensure_ascii=False) + "\n")
        text = report(directory.name, verdicts)
        (directory / "report.md").write_text(text)
        print(text)


if __name__ == "__main__":
    main(sys.argv[1:])
