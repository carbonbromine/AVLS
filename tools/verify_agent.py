"""离线重演工具对话，核对分区、真实业务、按风险复核和缓存计量。全程移除在线凭据。"""
from copy import deepcopy
import json
from pathlib import Path
import re
import tempfile

from verify_mind import DATA, ROOT, recorded, require, run

BASE = DATA / "agent"
FIELDS = "Calls Total Prompt Completion Hit Miss Reported".split()


def total(meters):
    rows = list(meters)
    for value in rows:
        require(set(value) == set(FIELDS) and all(type(n) is int and n >= 0 for n in value.values())
                and value["Reported"] == value["Calls"] and value["Prompt"] == value["Hit"] + value["Miss"]
                and value["Total"] == value["Prompt"] + value["Completion"], "incomplete service counters")
    return {key: sum(row[key] for row in rows) for key in FIELDS}


def meter(calls, name):
    return total(c["Meter"] for c in calls if c["Channel"] == name)


def summarize(label, usage):
    print(f"{label}: calls={usage['Calls']} tokens={usage['Total']} hits={usage['Hit']}/{usage['Prompt']} "
          f"({usage['Hit'] / usage['Prompt']:.1%}) misses={usage['Miss']}")


def tool(call, name):
    require(len(call["Tools"]) == 1 and call["Tools"][0]["Name"] == name, name)
    return json.loads(call["Tools"][0]["Arguments"])


def check_totals(data, prior):
    frames, usage = data["Frames"], data["Services"]
    start = usage["Restored"]
    require(usage["Protocol"] == 3 and start == len(prior) and frames[:start] == prior, "restored prefix")
    calls = [c for frame in frames[start:] for c in frame["Agent"]["Calls"]]
    for name, service in (("role", "Role"), ("dm", "Meaning")):
        count = meter(calls, name)
        require(count == usage[service + "Meter"] and count["Calls"] == usage[service + "Calls"]
                and count["Total"] == usage[service + "Tokens"], service)
    count = total(c["Meter"] for c in calls)
    require(count["Calls"] == len(calls) == data["Calls"] and count["Total"] == data["Tokens"], "double counting")
    return count


def check_frames(data):
    seen, read = set(), False
    frames = data["Frames"]
    for turn, f in enumerate(frames, 1):
        c, a, end = f["Cycle"], f["Agent"], f["Settled"]
        require(c["Turn"] == turn == end["Turn"] and c["Status"] == "Committed", turn)
        require(read or "下午一起去散步吗？" not in c["Experience"], "unread message")
        read = f["Message"]["Read"]
        require(read or not f["Message"]["Answer"], "reply before reading")
        calls = a["Calls"]
        role, dm = ([v for v in calls if v["Channel"] == key] for key in ("role", "dm"))
        require(1 <= len(role) <= 3 and len(dm) <= 4 and role + dm == calls, "tool budget")
        for call in calls:
            require(re.fullmatch("[A-F0-9]{64}", call["InputHash"]) and call["Meter"]["Calls"] == 1
                    and bool(call["Tools"]) != bool(call["Text"]), "invalid trace")
        if c["Verifying"]:
            require(len(role) == 1 and role[0]["Choice"] == "none" and not dm and turn > 1
                    and frames[turn - 2]["Settled"]["Stage"] == "Proposed", "unexpected confirmation")
        elif role[0]["Choice"] == "express":
            require(turn > 1 and frames[turn - 2]["Settled"]["Stage"] == "Ambiguous" and len(role) == 1,
                    "not a clarification")
        else:
            require(role[-1]["Choice"] == "none" and role[-1]["Text"] == c["Intention"], "not the final wording")
            for proposal in (t for v in role for t in v["Tools"] if t["Name"] == "arrange"):
                steps = json.loads(proposal["Arguments"])["steps"]
                require(len(steps) <= 6 and all(type(step) is int and 1 <= step <= 16 for step in steps), "binding")
        item = c["Interpretation"]
        require(bool(item) == bool(dm), "unexpected meaning request")
        if item:
            inp = item["Input"]
            require(set(inp) == {"HasWords", "Options", "Utterance", "Clarifying"} and
                    all(set(o) == {"Phrase", "NeedsWords"} and o["Phrase"] in c["Experience"]
                        for o in inp["Options"]), "private fields in meaning request")
            require(dm[0]["Choice"] == "check_reading" and "「" not in inp["Utterance"], "DM input")
        account = f["Economy"]
        require(account["Balance"] + account["Treasury"] == 10000 and
                sum(item["Fen"] for item in account["Recent"]) == account["Balance"], "ledger")
        if end["Stage"] == "Completed":
            key = end["OperationKey"]
            require(key > 0 and key not in seen and f["Submitted"]["Stage"] == "Admitted", "unbound outcome")
            seen.add(key)
        else:
            require(end["OperationKey"] == end["ActivityId"] == 0, "effect without an attempt")


def check_paths(traces):
    initial, same, later, new = (traces[n]["Frames"] for n in range(3, 7))
    first = tool(initial[0]["Agent"]["Calls"][0], "arrange")
    require(first["steps"] == [3, 1] and all(f"已有{n}步" in initial[i]["Agent"]["View"]["Plan"]
            for n, i in enumerate([1, 2, 4])), "verified progress")
    clarified = tool(initial[5]["Agent"]["Calls"][0], "express")
    inp = initial[5]["Cycle"]["Interpretation"]["Input"]
    require(inp["Clarifying"] == initial[4]["Cycle"]["Intention"] and inp["HasWords"] and
            clarified["words"] not in json.dumps(inp, ensure_ascii=False) and not initial[5]["Message"]["Answer"]
            and initial[6]["Message"]["Answer"] == clarified["words"], "who supplied the words")
    require(same[10]["Cycle"]["Verifying"] and same[10]["Economy"]["Skills"][0]["Level"] == 1
            and [f["Economy"]["Balance"] for f in same[11:15]] == [0, 1200, 1200, 2400] and
            same[-1]["World"]["Here"] == "home", "immediate continuation")
    old = later[10]["Agent"]["View"]
    require(later[10]["GapHours"] == 144 and not later[10]["Cycle"]["Verifying"] and
            old["Mode"] == "active" and first["goal"] in old["Plan"] and
            not (old["Memos"] or old["Recent"] or old["CanLookBack"]), "short and long horizons")
    before, after = (tool(c, "arrange") for c in later[10]["Agent"]["Calls"][:2])
    require(before["edit"] == "start" and after["edit"] == "revise" and after["steps"] == [2, 1]
            and "已有1步" in later[12]["Agent"]["View"]["Plan"] and
            later[12]["Cycle"]["Interpretation"]["Meaning"]["Sequence"] == {"First": 2, "Then": 1}
            and later[-1]["Economy"]["Skills"][0]["Level"] == 0 and later[-1]["World"]["Here"] == "home",
            "plan correction and no auto-execution")
    require(not traces[6]["Services"]["FullReview"] and
            [f["Settled"]["Action"] for f in new if f["Settled"]["Stage"] == "Completed"] ==
            ["drink", "read", "reply", "engage", "ride"] and new[-1]["Economy"]["Skills"][0]["Level"] == 1
            and new[-1]["World"]["Here"] == "studio", "live adaptive run")


def check_preview():
    text = run("--replay", BASE / "life-05.json", "--show-turn", 11)
    require(text.replace("\r\n", "\n").strip() == (BASE / "turn-11.txt").read_text(encoding="utf-8").strip(),
            "published preview differs from rebuilt messages")
    role, dm = text.split("[DM 系统说明]", 1)
    sections = ["人设", "长期任务", "最近行为与表态", "先前给自己的提醒，待核实", "记忆",
                "挂念", "当下感受", "反馈", "眼下的选择"]
    require(re.findall(r"【([^】]+)】", role) == sections and role.count("[角色 工具结果 arrange]") == 2,
            "role sections or appended replies")
    require("[DM 工具表] check_reading" in dm and "二十四元" not in dm and "小岚" not in dm, "persona in DM")
    require(not re.search(r"lc\.|OperationKey|Bearer |api[_-]key|reasoning_content", text, re.I), "leaked field")
    run("--replay", BASE / "life-05.json", "--show-turn", 15, success=False)
    print("Verified nine role sections, two local arrange results and a separate DM projection.")


def save(temp, data):
    path = Path(temp) / "derived.json"
    path.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
    return path


def check_reduction(temp, data, turns):
    # 在原始记录的副本上只去掉指定的语义复核请求。由实际 C# 策略决定消费哪些请求、能否得到完全相同的业务帧。
    # 包含历史的分支也必须从头重演。扣减计量时只看本进程新增的后缀。
    changed = deepcopy(data)
    usage = changed["Services"]
    require(usage.get("FullReview", True), "need full reference")
    usage["FullReview"] = False
    for turn in turns:
        calls = changed["Frames"][turn - 1]["Agent"]["Calls"]
        first = next(i for i, c in enumerate(calls) if c["Channel"] == "dm")
        check = tool(calls[first], "check_reading")
        removed = calls.pop(first + 1)
        require(removed["Choice"] == "none" and removed["Channel"] == "dm" and
                check == json.loads(removed["Text"]), "cannot omit a correction")
    calls = [c for f in changed["Frames"][usage["Restored"]:] for c in f["Agent"]["Calls"]]
    dm = meter(calls, "dm")
    usage.update(MeaningMeter=dm, MeaningCalls=dm["Calls"], MeaningTokens=dm["Total"])
    count = total(c["Meter"] for c in calls)
    changed.update(Calls=count["Calls"], Tokens=count["Total"])
    require("回放核对" in run("--replay", save(temp, changed)), "adaptive replay")
    summarize("offline subset only", count)
    return count


def verify_evaluation(temp):
    data = recorded("agent/evaluation.json")
    rows = data["Results"]
    cases = json.loads((ROOT / "tests/Avls.Life.Mind.Tests/fixtures/meaning-cases.json").read_text(encoding="utf-8"))
    for case in cases:
        case["Input"].setdefault("Clarifying", None)
        for key in ("Sequence", "Cue"):
            case["Expected"].setdefault(key, None)
    require([r["Example"] for r in rows] == cases and len(rows) == 24, "labels changed")
    different = [r["Example"]["Id"] for r in rows if r["Actual"] != r["Example"]["Expected"]]
    require(different == ["extra-effect"] and all(r["Actual"] == r["Initial"] and
            r["Actual"]["Pick"] == r["Example"]["Expected"]["Pick"] for r in rows), different)
    require(sum(r["Actual"]["Pick"] == 0 for r in rows) == 15, "abstentions")
    count = total(c["Meter"] for r in rows for c in r["Calls"])
    require(count == data["Meter"] and count["Total"] == data["Tokens"] and count["Calls"] == data["Calls"] == 48,
            "evaluation meter")
    require("24 条解释" in run("--replay-evaluation", BASE / "evaluation.json"), "evaluation replay")
    rows[0]["Calls"][1]["InputHash"] = "0" * 64
    run("--replay-evaluation", save(temp, data), success=False)
    print("Evaluation: exact=23/24 pick=24/24 unchanged by second pass=24/24")
    return count


def verify_comparison(original):
    d = recorded("agent/comparison.json")
    service = original["Services"]
    require(d["AgentRole"] == service["RoleMeter"] and d["AgentDm"] == service["MeaningMeter"], "foreign reference")
    pairs = [(f["Cycle"]["Turn"], f["Cycle"]["Interpretation"] is not None) for f in original["Frames"]]
    require([(r["Turn"], r["ClassicReading"] is not None) for r in d["Results"]] == pairs, "comparison coverage")
    control = total([d["ClassicRole"], d["ClassicDm"]])
    require(control["Calls"] == d["Calls"] == 22 and control["Total"] == d["Tokens"] == 7025
            and control["Hit"] == 1792 and control["Prompt"] == 6758, "comparison totals")
    summarize("matched classic", control)
    return control


def negative_tests(temp, source):
    edits = [("Agent", "Calls", 0, "InputHash", "F" * 64), ("Agent", "Calls", 0, "Tools", []),
             ("Agent", "Calls", 0, "Meter", "Miss", 999), ("Agent", "View", "Plan", "篡改的目标"),
             ("Agent", "Calls", 0, "Tools", 0, "Arguments",
              json.dumps(dict(memo="替换", edit="start", goal="目标", steps=[3, 1])))]
    for *path, value in edits:
        changed = deepcopy(source)
        node = changed["Frames"][0]
        for key in path[:-1]:
            node = node[key]
        node[path[-1]] = value
        run("--replay", save(temp, changed), success=False)
    for key, value in (("Protocol", 2), ("FullReview", False)):
        changed = deepcopy(source)
        changed["Services"][key] = value
        run("--replay", save(temp, changed), success=False)
    changed = deepcopy(source)
    changed["Frames"][-1]["Economy"]["Balance"] += 1
    output = run("--replay", save(temp, changed), "--show-turn", 1, success=False)
    require("[角色 本轮资料]" not in output, "displayed material from rejected session")
    run("--resume", BASE / "life-03.json", "--record", Path(temp) / "not-online.json", success=False)
    print("Rejected 8 altered sessions, an altered evaluation and offline --resume.")


def main():
    scratch = ROOT / "TestResults"
    scratch.mkdir(exist_ok=True)
    reads = {}
    totals = []
    with tempfile.TemporaryDirectory(dir=scratch) as temp:
        for i in range(1, 7):
            name = f"{'pilot' if i < 3 else 'life'}-{i:02d}.json"
            d = reads[i] = recorded("agent/" + name)
            count = check_totals(d, reads[3]["Frames"] if i in (4, 5) else [])
            summarize(name, count)
            totals.append(count)
            if i < 3:
                run("--replay", BASE / name, success=False)
                continue
            check_frames(d)
            require(f"回放核对 {len(d['Frames'])} 轮" in run("--replay", BASE / name), "session replay")
        check_paths(reads)
        check_preview()
        totals.append(verify_comparison(reads[3]))
        totals.append(verify_evaluation(temp))
        # 预先限定哪些轮次可以省去第二次语义复核，不能在重演失败时尝试修改其他帧。
        base = [1, 3, 8, 10]
        for n, turns in ((3, base), (4, base + [12, 14, 16]), (5, base + [11])):
            check_reduction(temp, reads[n], turns)
        negative_tests(temp, reads[3])
    partial = json.loads((BASE / "interrupted.json").read_text(encoding="utf-8"))["Attempts"]
    interrupted = total(d[key] for d in partial for key in ("Role", "Dm"))
    require(len(partial) == 4 and (interrupted["Calls"], interrupted["Total"]) == (13, 11123), "failed pilots")
    count = total([*totals, interrupted])
    require((count["Calls"], count["Total"]) == (196, 147752), "stage totals")
    summarize("Stage 3 including interrupted attempts", count)


if __name__ == "__main__":
    main()
