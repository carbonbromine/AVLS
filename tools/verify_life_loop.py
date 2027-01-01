"""从空实例重建自主运行、重用已核对的旧模型响应并拒绝错误事件证据。全程离线。"""
from copy import deepcopy
import json
import os
import re
import subprocess
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_mind import APP, DATA, ROOT, require

BASE = DATA / "life"
HISTORY = DATA / "history/default.json"
PRIVATE = re.compile(r'"native"|reasoning_content|sk-[A-Za-z0-9_-]{16,}|api[_-]key|Authorization|Bearer ', re.I)


def execute(*args, error=None):
    # 历史第 1–10 版工具沿用当时的未标版本配置。新协议直接使用 --life 和新的感知配置。
    previous = {"--baseline", "--motivation", "--planning", "--valuation", "--adaptive",
                "--resumable", "--portfolio", "--reflection", "--identity", "--from-history", "--recorded"}
    if "--profile" in args and not previous.intersection(args):
        args = ("--recorded", *args)
    env = os.environ.copy()
    env.pop("DEEPSEEK_API_KEY", None)
    result = subprocess.run(["dotnet", str(APP), "--life", *map(str, args)], cwd=ROOT, env=env,
                            capture_output=True, encoding="utf-8", timeout=60)
    require(result.returncode == (0 if error is None else 1), (args, "unexpected exit", result.returncode))
    if error is not None:
        require(error in result.stderr and "重演一致" not in result.stdout, (args, "missing rejection"))
    return result.stdout


def load(path):
    raw = path.read_text(encoding="utf-8")
    require(not PRIVATE.search(raw), "private field in public evidence")
    return json.loads(raw)


def ticks(text):
    # TimeSpan 的天数和秒以下刻度均用点分隔，先确定小时所在位置，避免跨天时丢失日期。
    clock, minutes, last = text.split(":")
    days, _, hours = clock.rpartition(".")
    seconds, _, fraction = last.partition(".")
    whole = ((int(days or 0) * 24 + int(hours)) * 60 + int(minutes)) * 60 + int(seconds)
    return whole * 10_000_000 + int(fraction.ljust(7, "0"))


def verify_parts(data, *, allow_in_flight=False, allow_blocked=False):
    sections = data["Parts"]
    check_count = 0
    previous = data["Start"]
    target = ticks(data["Start"]) + data["Minutes"] * 600_000_000
    away = data.get("Away") if data["Protocol"] >= 3 else None
    for number, part in enumerate(sections, 1):
        run = part["Run"]
        logs = run["Events"]
        require(run["Turns"] == 1 and len(logs) <= run["Steps"] <= 512, "budget")
        require(run["Stop"] == "TurnLimit" or run["Stop"] == "Horizon" and number == len(sections), "stop")
        if away and number == away["After"] + 1:
            # 离开期间禁止新决定，恢复时有可能尚未清醒。上段必须在没有在办交接时结束。
            gap = away["Hours"] * 36_000_000_000
            target += gap
            require(sections[number-2]["Run"]["Next"]["Mode"] == "Mind", "unsettled before gap")
            require(ticks(logs[0]["At"]) >= ticks(previous) + gap, "absence too short")
        else:
            require(previous == logs[0]["At"], "time continuity")
        require(ticks(run["Now"]) > ticks(logs[0]["At"]), "time advancement")
        require(ticks(run["Target"]) == target, "target")
        if run["Stop"] == "Horizon":
            require(run["Now"] == run["Target"], "did not reach target")
        else:
            require(run["Next"]["At"] == ticks(run["Now"]) and run["Next"]["Mode"] == "Mind", "turn limit")
        require(run["Next"]["Latest"] == logs[-1]["Latest"], "uncommitted report")
        decision = logs[0]["Decision"]
        require(decision["Turn"] == number and decision["Status"] == "Committed", "decision")
        require(all(e["Latest"]["Turn"] == number for e in logs), "foreign turn")
        stage = logs[0]["Latest"]
        if stage["Stage"] == "Admitted":
            require(stage["OperationKey"] == 0 and len(logs) >= 2, "admission")
            terminal = logs[-1]["Latest"]
            # 只有明确测试在途终点的档案允许保留接纳中的活动。原有的完整交接断言仍默认生效。
            pending = (allow_in_flight and number == len(sections) and run["Stop"] == "Horizon"
                       and run["Next"]["Mode"] == "Activity" and terminal["Stage"] in ("Running", "Accepted"))
            # 仅第八阶段指定的资源不足对照允许当场受阻。预留键要同样核对，但不能计作真实完成。
            blocked = (allow_blocked and terminal["Stage"] == "Blocked" and len(logs) == 2
                       and logs[0]["At"] == logs[1]["At"] and number < len(sections))
            if blocked:
                following = sections[number]
                require(following["Purpose"]["Update"]["Kind"] == "NotStarted" and
                        following["Valuation"]["Received"] is None and number > 1 and
                        part["Economy"] == sections[number-2]["Economy"], "blocked action changed income")
            require((terminal["Stage"] == "Completed" or pending or blocked) and
                    terminal["OperationKey"] > 0, "terminal")
            for e in logs[1:]:
                require(e["Cause"] == "Handoff" and e["Decision"] is None
                        and e["Latest"]["ActivityId"] == stage["ActivityId"]
                        and e["Latest"]["OperationKey"] == terminal["OperationKey"], "wrong handoff")
            check_count += int(not pending and not blocked)
        else:
            require(len(logs) == 1 and stage["ActivityId"] == 0, "unexpected effect")
        previous = run["Now"]
    return check_count


def reject_changes(data, scratch):
    changes = [
        (("Delivery",), "09:00:01"),
        (("Parts", 0, "Run", "Events", 0, "Cause"), "Revisit"),
        (("Parts", 1, "Run", "Events", 1, "Latest", "OperationKey"), 999),
        (("Parts", 2, "Run", "Events", 0, "Decision", "Experience"), "不应读到的内容"),
        (("Parts", 3, "Run", "Events", -1, "At"), "09:00:10.9999999"),
        (("Parts", 3, "Message", "Read"), False),
        (("Parts", 1, "Economy", "Balance"), 888),
        (("Parts", 5, "Run", "Next", "At"), 0),
        (("Role", "Total"), 0),
        (("Parts", 0, "Agent", "Calls", 0, "InputHash"), "BAD"),
    ]
    for path, value in changes:
        altered = deepcopy(data)
        node = altered
        for key in path[:-1]:
            node = node[key]
        require(node[path[-1]] != value, "mutation did not change anything")
        node[path[-1]] = value
        scratch.write_text(json.dumps(altered, ensure_ascii=False), encoding="utf-8")
        execute("--replay", scratch, error="不能复用旧回答" if path[-1] == "InputHash" else "与记录不同")
    # 反序列化可以补回某些缺省值，或只取最后一次同名字段，因此也要比对原始 JSON 结构。
    missing = deepcopy(data)
    require(missing["Parts"][0]["Run"]["Events"][0]["Decision"].pop("Verifying") is False, "default field")
    scratch.write_text(json.dumps(missing, ensure_ascii=False), encoding="utf-8")
    execute("--replay", scratch, error="与记录不同")
    duplicate = json.dumps(data, ensure_ascii=False).replace('"Read": false', '"Read": true, "Read": false', 1)
    require(duplicate.count('"Read"') == len(data["Parts"]) + 1, "duplicate injection")
    scratch.write_text(duplicate, encoding="utf-8")
    # 协议四引入职位和计量后，任何版本的重复字段都在解码前拒绝。
    execute("--replay", scratch, error="自主运行记录包含重复字段")
    # 键的排列和空白都不改变语义。
    scratch.write_text(json.dumps(data, ensure_ascii=False, sort_keys=True), encoding="utf-8")
    execute("--replay", scratch)
    return len(changes) + 2


def main():
    with TemporaryDirectory() as directory:
        dest = Path(directory)
        for label, args in (("offline", ["--baseline"]), ("archive", ["--from-history", HISTORY, "--rounds", 6])):
            evidence = BASE / (label + ".json")
            fresh = dest / evidence.name
            execute(*args, "--record", fresh)
            expected = load(evidence)
            require(load(fresh) == expected, (label, "changed behavior"))
            require("自主运行重演一致" in execute("--replay", evidence), (label, "missing replay"))
            completions = verify_parts(expected)
            parts = expected["Parts"]
            if label == "offline":
                require(expected["Source"] == "Offline" and completions == 7 and len(parts) == 8, label)
                require(parts[0]["Message"]["Found"] and not parts[0]["Message"]["Read"], "premature reading")
                require(parts[1]["Run"]["Events"][-1]["At"] == "09:03:05", "reading duration")
                require(parts[3]["Economy"]["Balance"] == 1200 and parts[3]["Economy"]["Treasury"] == 8800,
                        "payment")
                require(parts[-1]["Run"]["Now"] == "09:25:00" and parts[-1]["Run"]["Stop"] == "Horizon", label)
            else:
                require(expected["Source"] == "Archive" and completions == 3 and len(parts) == 6, label)
                source = load(HISTORY)["Frames"]
                require(all(p["Agent"] == f["Agent"] and p["Run"]["Events"][0]["Decision"] == f["Cycle"]
                            for p, f in zip(parts, source)), "old answers changed")
                require(parts[3]["Run"]["Events"][-1]["At"] == "09:00:11" and
                        parts[-1]["Run"]["Now"] == "09:00:15", "old timing reused")
                require(parts[-1]["Message"]["Answer"] == source[5]["Message"]["Answer"], "answer")
                require((expected["Role"]["Calls"], expected["Meaning"]["Calls"]) == (9, 4), "meters")
                failures = reject_changes(expected, dest / "mutations.json")
            print(f"{label} turns={len(parts)} completed={completions} steps={sum(p['Run']['Steps'] for p in parts)}"
                  f" stop={parts[-1]['Run']['Stop']} at={parts[-1]['Run']['Now']}")
        # 时间上界可截在行动进行中。给出很远的目标也不能越过需要下一轮的时点。
        for rounds, minutes in ((1, 1), (12, 180)):
            capped = dest / f"capped-{rounds}.json"
            execute("--baseline", "--rounds", rounds, "--minutes", minutes, "--record", capped)
            require("自主运行重演一致" in execute("--replay", capped), "capped run replay")
            parts = load(capped)["Parts"]
            last = parts[-1]["Run"]
            require(len(parts) == rounds and ticks(last["Now"]) <= ticks(last["Target"]), "capped run")
            if rounds == 1:
                require(last["Stop"] == "Horizon" and last["Now"] == last["Target"]
                        and last["Next"]["Mode"] == "Activity" and last["Next"]["Latest"]["Stage"] == "Running"
                        and not parts[-1]["Message"]["Read"], "activity should still be running")
            else:
                require(last["Stop"] == "TurnLimit" and ticks(last["Now"]) < ticks(last["Target"])
                        and last["Next"]["Mode"] == "Mind" and last["Next"]["At"] == ticks(last["Now"]),
                        "missed the turn limit")
            print(f"minutes={minutes} turns={rounds} stop={last['Stop']} at={last['Now']} next={last['Next']['Mode']}")
        rejected = dest / "incompatible.json"
        execute("--from-history", HISTORY, "--rounds", 7, "--record", rejected, error="不能复用旧回答")
        require(not rejected.exists(), "saved an incomplete run")
        execute("--record", fresh, error="新档案路径无效")
        execute("--rounds", 13, error="轮数不合法")
        execute("--minutes", 0, error="轮数不合法")
        execute("--rounds", 3, "--rounds", 1, error="选项不能重复")
        execute("--record", "--live", error="缺少文件名")
        execute("--from-history", "--rounds", 1, error="缺少文件名")
        execute("--replay", fresh, "--live", error="使用 --life")
        execute("--live", "--from-history", HISTORY, error="--live 与 --from-history 不能同时使用")
        execute("--live", error="缺少进程级")
        print(f"Rejected {failures} evidence mutations, a divergent seventh request, overwrites and invalid modes.")
        print("Life loop and strict replay passed offline. No online requests.")


if __name__ == "__main__":
    main()
