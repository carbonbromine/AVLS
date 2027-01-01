"""离线核查两阶段真实记录、独立语义评估与跨进程延续，运行时移除模型凭据。"""
from copy import deepcopy
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DATA = ROOT / "docs/evidence/mind"
APP = ROOT / "samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll"


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def run(*args, success=True):
    env = os.environ.copy()
    env.pop("DEEPSEEK_API_KEY", None)
    result = subprocess.run(["dotnet", str(APP), *map(str, args)], cwd=ROOT, env=env,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=60)
    require((result.returncode == 0) == success,
            f"Unexpected exit {result.returncode}: " + result.stderr.decode("utf-8", "replace")[:350])
    return result.stdout.decode("utf-8", "replace")


def check_archive():
    calls = tokens = 0
    archive = {}
    for number in range(1, 6):
        path = DATA / f"deepseek-{number:02d}.json"
        raw = path.read_text(encoding="utf-8")
        require(not re.search(r"sk-[a-zA-Z0-9]{16,}|Bearer |api[_-]key|reasoning_content|Authorization",
                              raw, re.I), "Unexpected private field in evidence")
        data = json.loads(raw)
        archive[number] = (path, data)
        frames = data["Frames"]
        require(data["Source"] == "DeepSeek" and data["Calls"] == 2 * len(frames) == 16, path)
        calls += data["Calls"]
        tokens += data["Tokens"]
        keys = set()
        read = False
        for i, frame in enumerate(frames, 1):
            cycle, end = frame["Cycle"], frame["Settled"]
            require(cycle["Turn"] == end["Turn"] == i and cycle["Status"] == "Committed", (path, i))
            view = cycle["Experience"]
            require(not any(x in view for x in ("lc.activity", "operationKey", "ActivityId", "lc.dm",
                                                "lc.mind", "access_token")), (path, i, "internal data"))
            require(read or "下午一起去散步吗？" not in view, (path, i, "unread message leaked"))
            read = frame["Message"]["Read"]
            require(not frame["Message"]["Answer"] or read, (path, i, "answer before reading"))
            account = frame["Economy"]
            require(account["Balance"] + account["Treasury"] == 10000, (path, i, "ledger"))
            if end["Stage"] == "Completed":
                key = end["OperationKey"]
                require(key > 0 and key not in keys and frame["Submitted"]["Stage"] == "Admitted", (path, i))
                keys.add(key)
            else:
                require(end["ActivityId"] == end["OperationKey"] == 0, (path, i, "unexpected attempt"))
        require(len(keys) == [0, 2, 6, 2, 4][number - 1], (path, "action count"))
        print(f"{path.name} calls={data['Calls']} tokens={data['Tokens']} completed={len(keys)}")
    print(f"Recorded service totals: calls={calls} tokens={tokens}")
    for index, balance in ((3, 1200), (5, 0)):
        final = archive[index][1]["Frames"][-1]
        require(final["Economy"]["Balance"] == balance and final["World"]["Here"] == "studio" and
                final["Message"]["Answer"], (index, "unexpected final state"))
    return archive


def recorded(name):
    raw = (DATA / name).read_text(encoding="utf-8")
    require(not re.search(r"sk-[a-zA-Z0-9]{16,}|Bearer |api[_-]key|reasoning_content|Authorization",
                          raw, re.I), (name, "unexpected private field"))
    data = json.loads(raw)
    require(data["Source"] == "DeepSeek" and data["Calls"] > 0 and data["Tokens"] > 0, name)
    return data


def verify_evaluation(file, fixture, expected_differences):
    data = recorded(file)
    cases = json.loads((ROOT / "tests/Avls.Life.Mind.Tests/fixtures" / fixture).read_text(encoding="utf-8"))
    rows = data["Results"]
    require([r["Example"] for r in rows] == cases, (file, "frozen labels changed"))
    mismatches = [r["Example"]["Id"] for r in rows if r["Example"]["Expected"] != r["Actual"]]
    require(mismatches == expected_differences, (file, mismatches))
    require(all(r["Example"]["Expected"]["Pick"] == r["Actual"]["Pick"] for r in rows), (file, "selection"))
    extra = sum(r["Actual"].get("Sequence") is not None or r["Actual"].get("Cue") is not None for r in rows)
    require(data["Calls"] == len(rows) + extra, (file, "calls"))
    print(f"{file} exact={len(rows) - len(mismatches)}/{len(rows)} calls={data['Calls']} tokens={data['Tokens']}")
    return data


def normalize(frames):
    # 添加顺序和回忆主题核对前没有这两个键。只补齐已定义的空缺省，其他所有字段仍须逐项一致。
    copy = deepcopy(frames)
    for frame in copy:
        item = frame["Cycle"].get("Interpretation")
        if item:
            item["Meaning"].setdefault("Sequence", None)
            item["Meaning"].setdefault("Cue", None)
    return copy


def verify_session(number, data, prior):
    frames, usage = data["Frames"], data["Services"]
    prefix = usage["Restored"]
    require(prefix == len(prior) and normalize(frames[:prefix]) == normalize(prior), (number, "history mismatch"))
    require(0 < len(frames) - prefix <= 12 and len(frames) <= 24, number)
    new = frames[prefix:]
    role = sum(1 if f["Cycle"].get("Verifying") else 2 for f in new if f["Cycle"]["Turn"])
    questions = [f["Cycle"]["Interpretation"] for f in new if f["Cycle"].get("Interpretation")]
    meaning = len(questions) + sum(q["Meaning"].get("Sequence") is not None or q["Meaning"].get("Cue") is not None
                                   for q in questions)
    require(usage["RoleCalls"] == role and usage["MeaningCalls"] == meaning, (number, "service call counts"))
    require(usage["RoleTokens"] + usage["MeaningTokens"] == data["Tokens"] and role + meaning == data["Calls"],
            (number, "service totals"))
    require(usage.get("Protocol", 0) == (2 if number >= 3 else 0), (number, "version"))
    seen = set()
    read = False
    for i, frame in enumerate(frames, 1):
        c, end = frame["Cycle"], frame["Settled"]
        require(c["Status"] == "Committed" and c["Turn"] == end["Turn"] == i, (number, i))
        require(read or "下午一起去散步吗？" not in c["Experience"], (number, i, "unread message"))
        read = frame["Message"]["Read"]
        require(not frame["Message"]["Answer"] or read, (number, i, "message"))
        account = frame["Economy"]
        require(account["Balance"] + account["Treasury"] == 10000 and
                sum(row["Fen"] for row in account["Recent"]) == account["Balance"], (number, i, "ledger"))
        detail = c.get("Interpretation")
        if detail:
            inp = detail["Input"]
            require(set(inp) == {"Utterance", "HasWords", "Options"} and
                    all(set(o) == {"Phrase", "NeedsWords"} and o["Phrase"] in c["Experience"]
                        for o in inp["Options"]), (number, i, "foreign field or missing option"))
            if inp["HasWords"]:
                require("「" not in inp["Utterance"] and "」" not in inp["Utterance"], (number, i, "body"))
        if c.get("Verifying"):
            require(i > 1 and frames[i - 2]["Settled"]["Stage"] == "Proposed", (number, i, "no proposal"))
        if end["Stage"] == "Completed":
            require(frame["Submitted"]["Stage"] == "Admitted" and end["OperationKey"] > 0 and
                    end["OperationKey"] not in seen, (number, i, "attempt"))
            seen.add(end["OperationKey"])
        else:
            require(end["OperationKey"] == end["ActivityId"] == 0, (number, i, "effect before permission"))
    print(f"semantic-life-{number:02d} restored={prefix} new={len(new)} role={role} dm={meaning} tokens={data['Tokens']}")


def check_semantics(temp):
    first = verify_evaluation("semantic-evaluation.json", "meaning-cases.json", ["direction-a", "permutation"])
    order = verify_evaluation("semantic-order.json", "meaning-order.json", [])
    recall = verify_evaluation("semantic-recall.json", "meaning-recall.json", ["recall-object"])
    sessions = {}
    for number, parent in enumerate((0, 1, 0, 3, 4, 3), 1):
        name = f"semantic-life-{number:02d}.json"
        data = recorded(name)
        old = sessions[parent]["Frames"] if parent else []
        verify_session(number, data, old)
        sessions[number] = data
        if number >= 3:
            count = len(data["Frames"])
            require(f"回放核对 {count} 轮" in run("--replay", DATA / name), (name, "replay"))
        else:
            run("--replay", DATA / name, success=False)
    for k, turn in (("pair-live-08", 8), ("pair-live-12", 12)):
        row = next(r for r in order["Results"] if r["Example"]["Id"] == k)
        original = sessions[3]["Frames"][turn - 1]["Cycle"]["Interpretation"]
        require(original["Input"] == row["Example"]["Input"] and original["Meaning"]["Kind"] == "multiple", k)
    restored = sessions[5]["Frames"]
    require(restored[12]["GapHours"] == 144 and "约6天前" in restored[12]["Cycle"]["Experience"], "time gap")
    require(restored[19]["Settled"]["Stage"] == "Proposed" and restored[19]["Economy"]["Balance"] == 0 and
            restored[20]["Cycle"]["Verifying"] and restored[20]["Economy"]["Balance"] == 1200, "restored proposal")
    final = sessions[6]["Frames"]
    require(final[12]["GapHours"] == 144 and "不能当作现状" in final[12]["Cycle"]["Experience"], "distant cue")
    require(final[18]["Settled"]["Stage"] == "Recall" and "约6天前" in final[19]["Cycle"]["Experience"], "active recall")
    query = next(q for q in recall["Results"] if q["Example"]["Id"] == "recall-live-19")
    require(query["Example"]["Input"] == final[18]["Cycle"]["Interpretation"]["Input"] and
            query["Actual"]["Cue"] == 2 and query["Actual"]["Pick"] == 0, "same history recall")
    require(final[-1]["Economy"]["Balance"] == 2400 and len(final[-1]["Economy"]["Recent"]) == 2, "actual wages")
    # 不让回放退化成按帧读取预设结果。对候选、分类、确认阶段、缺席时距和最终账户分别做负对照。
    mutations = [(0, ("Cycle", "Interpretation", "Input", "Options", 0, "Phrase"), "不可见的候选"),
                 (0, ("Cycle", "Interpretation", "Meaning", "Pick"), 99),
                 (1, ("Cycle", "Verifying"), False), (12, ("GapHours",), 143),
                 (23, ("Economy", "Balance"), 2401)]
    for index, path, value in mutations:
        changed = deepcopy(sessions[6])
        dest = changed["Frames"][index]
        for field in path[:-1]:
            dest = dest[field]
        dest[path[-1]] = value
        edited = Path(temp) / "modified-session.json"
        edited.write_text(json.dumps(changed), encoding="utf-8")
        run("--replay", edited, success=False)
    all_runs = [first, order, recall, *sessions.values()]
    totals = sum(d["Calls"] for d in all_runs), sum(d["Tokens"] for d in all_runs)
    require(totals == (180, 60864), totals)
    print(f"Semantic evidence: calls={totals[0]} tokens={totals[1]}, 4 full replays, 5 tamper checks passed.")


def main():
    archive = check_archive()
    for i in (3, 5):
        path, data = archive[i]
        require("回放核对 8 轮" in run("--replay", path), "recorded replay failed")
    # 伪造最终余额，检查重演确实重算了业务结果；只比对文字会漏掉此篡改。
    scratch = ROOT / "TestResults"
    scratch.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=scratch) as temp:
        fake = Path(temp) / "edited.json"
        data["Frames"][-1]["Economy"]["Balance"] += 1
        fake.write_text(json.dumps(data), encoding="utf-8")
        run("--replay", fake, success=False)
        clean = Path(temp) / "offline.json"
        run("--record", clean)
        run("--replay", clean)
        require(json.loads(clean.read_text(encoding="utf-8"))["Calls"] == 0, "offline used model")
        check_semantics(temp)
    print("Verified replay of runs 03 and 05, altered ledger rejection and offline round trip.")


if __name__ == "__main__":
    main()
