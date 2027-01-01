"""第四阶段的原始历史、私有字段隔离、受限恢复和同输入对照。仅离线运行。"""
from copy import deepcopy
import json
from pathlib import Path
import re
import sys
import tempfile

from verify_agent import check_frames, meter, summarize, total
from verify_mind import DATA, require, run

BASE = DATA / "history"
PRIVATE = re.compile(r'"native"|reasoning_content|sk-[A-Za-z0-9_-]{16,}|api[_-]key|Authorization|Bearer ', re.I)


def public(name):
    body = (BASE / f"{name}.json").read_text(encoding="utf-8")
    require(not PRIVATE.search(body), "private data in public evidence")
    return json.loads(body)


def calls(frames):
    return [call for frame in frames for call in frame["Agent"]["Calls"]]


def check_record(name, previous=None):
    data = public(name)
    frames, usage = data["Frames"], data["Services"]
    policy = usage["Policy"]
    prior = [] if previous is None else previous["Frames"]
    start = usage["Restored"]
    require(usage["Protocol"] == 4 and not policy["Thinking"] and bool(prior) == bool(start)
            and start == len(prior) and frames[:start] == prior, (name, "restored prefix"))
    if previous:
        require(policy == previous["Services"]["Policy"], "resume policy changed")
    check_frames(data)
    budget = policy["Budget"]
    windows = []
    for n, frame in enumerate(frames):
        batch = frame["Agent"]["Calls"]
        role = [c for c in batch if c["Channel"] == "role"]
        require(all(("Wire" in c) == (c["Channel"] == "role") for c in batch), "DM got private role state")
        window = role[0]["Wire"]["Prior"]
        for c in role:
            wire = c["Wire"]
            require(set(wire) == {"Ids", "EmptyBody", "ReplyHash", "Prior"}
                    and len(wire["Ids"]) == len(c["Tools"]) and re.fullmatch("[0-9A-F]{64}", wire["ReplyHash"])
                    and wire["Prior"] == window, "unexpected shape or changed prefix within a turn")
        require(window["Turns"] + window["Dropped"] == n and 0 <= window["Turns"] <= budget["MaxTurns"]
                and 0 <= window["Bytes"] <= budget["MaxBytes"]
                and bool(window["Turns"]) == bool(window["Bytes"]), (name, n, window))
        windows.append(window["Turns"])
    new = calls(frames[start:])
    for channel, label in [("role", "Role"), ("dm", "Meaning")]:
        require(meter(new, channel) == usage[label + "Meter"], (name, channel))
    count = total(c["Meter"] for c in new)
    require(count["Calls"] == len(new) == data["Calls"] and count["Total"] == data["Tokens"], "double counting")
    summarize(name, count)
    print("  history turns", windows)
    return data, windows


def paired(name, data):
    control = public(name + "-control")
    original = [c for c in calls(data["Frames"]) if c["Channel"] == "role" and c["Wire"]["Prior"]["Turns"]]
    pairs = control["Pairs"]
    require(len(pairs) == len(original) > 0, "partial counterfactual")
    for pair, source in zip(pairs, original):
        require(pair["OriginalHash"] == source["InputHash"] != pair["ControlHash"]
                and pair["Window"] == source["Wire"]["Prior"] and pair["WithHistory"] == source["Meter"]
                and pair["Choice"] == source["Choice"], "unmatched input")
    if name == "default":
        require(sum(pair["ControlEnvelopeValid"] is False for pair in pairs) == 3, "control envelope metric")
    for side in ("WithHistory", "WithoutHistory"):
        measure = total(p[side] for p in pairs)
        require(measure == control[side], "inconsistent paired total")
        summarize(f"{name}/{side}", measure)
        cost = measure["Miss"] + measure["Hit"] / 50
        print(f"  input-equivalent={cost:.2f} total-equivalent={cost + measure['Completion'] * 4:.2f}")
    # 同时重建有历史和无历史的两个请求摘要。对照回复不进世界，不要求生成同一行为。
    result = run("--replay", BASE / f"{name}.json", "--check-comparison", BASE / f"{name}-control.json")
    require(f"{len(pairs)} 对输入" in result, "control inputs not rebuilt")
    return len(pairs)


def public_metrics(paths):
    """仅选择计数及窗口大小。原生字段只计算长度，不写出原文、模型编号、工具参数或提示。"""
    segments = []
    prior = []
    for file in paths:
        path = Path(file)
        require(path.name.endswith(".local.json"), "expected local-only file")
        run("--replay", path)
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        usage, frames = data["Services"], data["Frames"]
        require(usage["Protocol"] == 4 and usage["Policy"]["Thinking"] and usage["Restored"] == len(prior)
                and frames[:len(prior)] == prior, "missing private history")
        batch = calls(frames[len(prior):])
        role = [c for c in batch if c["Channel"] == "role"]
        require(all(("Wire" in c) == (c["Channel"] == "role") for c in batch), "wrong owner")
        lengths = [len(c["Wire"]["Native"]) for c in role]
        # 重建一份严格封闭的数字结构，不复制原始字典中的其他字段。
        def size(window):
            return [int(window[key]) for key in ("Turns", "Bytes", "Dropped")]
        segments.append({"Restored": len(prior), "Added": len(frames) - len(prior),
                         "Role": meter(batch, "role"), "Dm": meter(batch, "dm"),
                         "PriorSizes": [size(f["Agent"]["Calls"][0]["Wire"]["Prior"]) for f in frames[len(prior):]],
                         "ContinuationLengths": lengths})
        prior = frames
    return segments


def verify_metrics(metrics):
    restored = 0
    for entry in metrics:
        require(set(entry) == {"Restored", "Added", "Role", "Dm", "PriorSizes", "ContinuationLengths"}
                and entry["Restored"] == restored and entry["Added"] == len(entry["PriorSizes"])
                and len(entry["ContinuationLengths"]) == entry["Role"]["Calls"]
                and all(type(n) is int and 0 <= n <= 16_384 for n in entry["ContinuationLengths"]), "bad counters")
        for n, (turns, size, dropped) in enumerate(entry["PriorSizes"], restored):
            require(turns + dropped == n and 0 <= turns <= 16 and 0 <= size <= 49_152, "private window overflow")
        restored += entry["Added"]
    lengths = [n for entry in metrics for n in entry["ContinuationLengths"]]
    require(0 in lengths and max(lengths) > 0, "missing empty or nonempty continuation")
    summarize("thinking/role", total(e["Role"] for e in metrics))
    summarize("thinking/dm", total(e["Dm"] for e in metrics))


def tamper(data):
    with tempfile.TemporaryDirectory() as temp:
        path = Path(temp) / "changed.json"
        for key in ("Ids", "ReplyHash", "Prior", "EmptyBody", "Native", "Mode", "Budget"):
            fake = deepcopy(data)
            wire = fake["Frames"][0]["Agent"]["Calls"][0]["Wire"]
            if key == "Ids":
                wire[key][0] += "x"
            elif key == "Prior":
                wire[key]["Turns"] += 1
            elif key == "Mode":
                fake["Services"]["Policy"]["Thinking"] = True
            elif key == "Budget":
                fake["Services"]["Policy"]["Budget"]["MaxBytes"] = 262145
            else:
                wire[key] = "tampered"
            path.write_text(json.dumps(fake, ensure_ascii=False), encoding="utf-8")
            require("系统说明" not in run("--replay", path, "--show-turn", 1, success=False), key)
        fake = public("default-control")
        fake["Pairs"][0]["ControlHash"] = "0" * 64
        path.write_text(json.dumps(fake, ensure_ascii=False), encoding="utf-8")
        run("--replay", BASE / "default.json", "--check-comparison", path, success=False)
        run("--replay", BASE / "default.json", "--no-history", success=False)
        run("--replay", BASE / "default.json", "--history-turns", 3, success=False)


def verify():
    for name in ("initial", "default"):
        data, sizes = check_record(name)
        require(sizes == list(range(len(sizes))), "non-append-only history")
        paired(name, data)
    long_run, sizes = check_record("continued", data)
    require(sizes == list(range(13)) and long_run["Services"]["Restored"] == 10
            and [f["Economy"]["Balance"] for f in long_run["Frames"][-3:]] == [1200, 2400, 2400],
            "cross-session replay or ledger")
    expired, sizes = check_record("expired", data)
    arrival = expired["Frames"][len(data["Frames"])]
    view = arrival["Agent"]["View"]
    require(sizes[-2:] == [0, 1] and arrival["GapHours"] == 6 and "已有1步" in view["Plan"]
            and not (view["Memos"] or view["Recent"] or view["CanLookBack"])
            and arrival["Economy"]["Balance"] == data["Frames"][-1]["Economy"]["Balance"], "lost durable progress")
    short, _ = check_record("small")
    continued, sizes = check_record("small-continued", short)
    require(sizes == [0, 1, 2, 3, 4, 5, 2, 3] and continued["Frames"][6]["Message"]["Answer"],
            "incorrect batch trim or failed continuation")
    for name, n in (("small", 4), ("small-continued", 7), ("expired", 11), ("continued", 13)):
        text = run("--replay", BASE / f"{name}.json", "--show-turn", n)
        require("[角色 历史]" in text and "字节" in text and not PRIVATE.search(text), "unsafe preview")
    verify_metrics(public("thinking-metrics"))
    tamper(data)
    print("History verification passed offline.")


if __name__ == "__main__":
    if len(sys.argv) == 1:
        verify()
    else:
        require(sys.argv[1] == "--check-private" and len(sys.argv) >= 3, "expected --check-private <local files>")
        require(public_metrics(sys.argv[2:]) == public("thinking-metrics"), "private evidence differs")
        print("Private replay and aggregate metrics match.")
