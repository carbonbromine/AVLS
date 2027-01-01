"""独立核对第十一版的本人编辑、在办交接、长期自述、历史淘汰和离线恢复。全程移除在线凭据。"""
from collections import Counter
from copy import deepcopy
import json
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from verify_life_loop import load, ticks
from verify_mind import APP, DATA, ROOT, require

BASE = DATA / "subjective"


def run(*args, error=None):
    env = os.environ.copy()
    env.pop("DEEPSEEK_API_KEY", None)
    if not {"--replay", "--resume", "--recorded"}.intersection(args):
        args = ("--subjective", *args)
    result = subprocess.run(["dotnet", str(APP), "--life", *map(str, args)], cwd=ROOT, env=env,
                            capture_output=True, encoding="utf-8", timeout=90)
    require(result.returncode == int(error is not None), (args, "unexpected exit", result.stderr[-250:]))
    if error:
        require(error in result.stderr and "重演一致" not in result.stdout, (args, "missing rejection", error))
    elif "--replay" in args:
        require("重演一致" in result.stdout, "failed to reconstitute the simulation")


def audit(data, live):
    require(data["Protocol"] == 11 and data["Source"] == ("DeepSeek" if live else "Offline")
            and data["Thinking"] is False and "Profile" not in data, "not a public subjective run")
    require(set(data["Perception"]) == {"Needs", "Links", "Breadth", "Persistence", "Reactivity", "During"},
            "non-perceptual configuration")
    require(len(data["Parts"]) == data["Rounds"], "incomplete evidence")
    absent = {gap["After"] + 1: gap["Hours"] for gap in [data.get("Away"), *data.get("MoreAway", [])] if gap}
    seen, finished = Counter(), {}
    goal, done, remaining, outlook = "", 0, [], None
    calls = {"role": Counter(), "dm": Counter()}
    previous = ticks(data["Start"])
    for n, part in enumerate(data["Parts"], 1):
        where = f"turn {n}"
        require(not {"Purpose", "Valuation", "Revision", "Portfolio", "Reflection", "Identity", "Values"}
                .intersection(part), where + " scripted judgement")
        trajectory, journal = part["Run"], part["Journal"]
        events = trajectory["Events"]
        opening, = (e for e in events if e.get("Decision"))
        decision, stage = opening["Decision"], opening["Latest"]["Stage"]
        require(decision["Status"] == "Committed" and decision["Turn"] == n, where + " wrong window")
        require(ticks(events[0]["At"]) >= previous + absent.get(n, 0) * 36_000_000_000, where + " backwards time")
        previous = ticks(trajectory["Now"])
        seen[stage] += 1
        for e in events:
            if watch := e.get("Watch"):
                require(watch["Progress"]["Action"] in watch["Voice"] and not
                        {"Current", "Best", "Friction", "Margin", "PreferSwitch", "Pause"}.intersection(watch),
                        where + " missing factual progress or injected judgement")
                seen["observation"] += 1
        agent = part["Agent"]
        require(bool(agent) == live, where + " wrong actor")
        edits = []
        if live:
            view = agent["View"]
            require(view.get("Outlook") == (outlook and outlook["Text"]), where + " self-description drift")
            if goal:
                require(goal in view["Plan"], where + " missing stated goal")
            for call in agent["Calls"]:
                side = call["Channel"]
                calls[side].update(call["Meter"])
                for tool in call["Tools"]:
                    allowed = {"check_reading"} if side == "dm" else {"read_earlier", "arrange", "express", "weigh"}
                    require(tool["Name"] in allowed, where + " foreign tool")
                    if tool["Name"] == "arrange":
                        edits.append(json.loads(tool["Arguments"]))
            require(not edits or not decision["Verifying"] and opening["Cause"] != "Reconsider",
                    where + " edits during confirmation or action")
            prior = agent["Calls"][0]["Wire"]["Prior"]
            if n in absent:
                require(prior["Bytes"] == prior["Turns"] == 0 and prior["Dropped"] > 0
                        and not view["Memos"] and not view["Recent"] and not view["CanLookBack"]
                        and goal and outlook, where + " absence did not separate recent and persistent memory")
                seen["absence"] += 1
            elif prior["Dropped"]:
                seen["trimmed"] += 1
        # 工具可能先被拒绝并重填。只核对最终被本人提交的编辑，不能累加草稿。
        edit = edits[-1] if edits else {}
        how = edit.get("edit", "keep")
        if how in ("start", "drop"):
            goal, done, remaining = edit["goal"], 0, []
        if how in ("start", "revise"):
            if edit["steps"]:
                choices, = (line.split("：", 1)[1].removesuffix("。").split("、")
                            for line in decision["Experience"].splitlines() if line.startswith("此刻我想得到的做法有："))
                require(all(1 <= index <= len(choices) for index in edit["steps"]), where + " invisible option")
                remaining = [choices[index - 1] for index in edit["steps"]]
            else:
                remaining = []
            seen[how] += 1
        if "outlook" in edit:
            require(view.get("Basis"), where + " no experienced result")
            outlook = journal["Outlook"]
            if edit["outlook"]:
                require(outlook["Text"] == edit["outlook"] and outlook["Turn"] == n and
                        outlook["At"] == ticks(opening["At"]) and outlook["ExperienceTurn"] in finished and
                        view["Basis"].endswith(outlook["Experience"]), where + " invented self-description")
            else:
                require(outlook is None, where + " not withdrawn")
            seen["written"] += 1
        require(journal["Goal"] == goal and journal["Outlook"] == outlook, where + " unauthored edit")
        if opening["Cause"] != "Reconsider":
            require(journal["Turn"] == n and journal["Memo"] == edit.get("memo", ""), where + " wrong memo")
        final = events[-1]["Latest"]
        if stage in {"Wait", "Ambiguous", "Unsupported", "Compound", "Proposed"}:
            require(len(events) == 1 and final["ActivityId"] == final["OperationKey"] == 0, where + " escaped")
        if final["Stage"] == "Blocked":
            require(stage == "Admitted" and final["OperationKey"] > 0 and final["ActivityId"] > 0 and
                    part["Message"] == data["Parts"][n - 2]["Message"] and
                    part["Economy"] == data["Parts"][n - 2]["Economy"], where + " effect before start")
            seen["blocked"] += 1
        if final["Stage"] == "Completed":
            require(final["OperationKey"] > 0 and final["OperationKey"] not in finished.values()
                    and final["Turn"] not in finished and final["ActivityId"] == opening["Latest"]["ActivityId"],
                    where + " duplicate or wrong operation")
            finished[final["Turn"]] = final["OperationKey"]
        if journal["Done"] != done:
            require(final["Stage"] == "Completed" and remaining and journal["Done"] == done + 1,
                    where + " unverified completion")
            done += 1
            remaining = remaining[1:]
            seen["progress"] += 1
        require(journal["Remaining"] == remaining, where + " changed steps")
    if live:
        for side, name in [("role", "Role"), ("dm", "Meaning")]:
            require(dict(calls[side]) == data[name] and calls[side]["Calls"] > 0, name + " incomplete usage")
    seen["completed"] = len(finished)
    return seen


def negative_cases(offline, live, temp):
    changed, result = temp / "changed.json", temp / "result.json"

    def save(data):
        changed.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")

    for path, value in [(("Journal", "Done"), 123), (("Journal", "Memo"), "伪造的经历"),
                        (("Economy", "Balance"), 888), (("Run", "Events", 0, "Decision", "Intention"), "外部改写")]:
        data = deepcopy(offline)
        node = data["Parts"][-1]
        for key in path[:-1]:
            node = node[key]
        require(node[path[-1]] != value, "ineffective mutation")
        node[path[-1]] = value
        save(data)
        run("--resume", changed, "--rounds", 1, "--record", result, error="与记录不同")
        require(not result.exists(), "failed resume produced output")
    for field in ("Journal", "Agent"):
        data = deepcopy(live)
        if field == "Journal":
            next(p for p in data["Parts"] if p["Journal"]["Outlook"])["Journal"]["Outlook"]["ExperienceTurn"] = 0
        else:
            next(p for p in data["Parts"] if p["Agent"]["View"].get("Outlook"))["Agent"]["View"]["Outlook"] = "伪造自述"
        save(data)
        run("--replay", changed, error="与记录不同")
    run("--record", changed, error="新档案路径无效")
    run("--persona", "a\nb", error="单行人设")
    run("--thinking", error="原生思考仅用于")
    run("--recorded", "--persona", "旧版", error="只用于当前协议")
    save({**offline["Perception"], "Planning": {}})
    run("--profile", changed, error="配置的 JSON 结构或字段无效")


def frequent_reviews(offline, temp):
    # 无需求表、无搁置容量、每分钟复查。多次从等待途中决定的状态恢复，不能凭开窗创建任务。
    profile = temp / "minimal.json"
    config = deepcopy(offline["Perception"])
    config.update(Needs=[], Links=[])
    config["During"].update(ReviewMinutes=1, QuietSeconds=5, Capacity=0)
    profile.write_text(json.dumps(config), encoding="utf-8")
    previous, parts = None, []
    for end in (12, 24, 36, 48):
        output = temp / f"round-{end}.json"
        args = ("--profile", profile, "--minutes", 180, "--start", 0, 0, 280) if previous is None else (
            "--resume", previous)
        run(*args, "--rounds", 12, "--record", output)
        current = load(output)
        require(current["Perception"] == config and len(current["Parts"]) == end and
                current["Parts"][:-12] == parts, "implicit configuration or revised history")
        previous, parts = output, current["Parts"]
    states = audit(current, False)
    require(states["Continued"] > 0 and any(part["Run"]["Next"]["Mode"] == "Reconsider"
            for part in parts[11:-1:12]), "no in-flight resume")
    run("--replay", previous)
    overflow = temp / "too-many.json"
    run("--resume", previous, "--rounds", 1, "--record", overflow, error="四十八轮")
    require(not overflow.exists(), "over-budget file")
    print("48-turn offline run without prescribed needs", dict(states), flush=True)


def main():
    offline, life, personal = (BASE / f"{name}.json" for name in ("offline", "live-life", "live-journal"))
    gap = BASE / "live-after-gap.json"
    original, branch = load(life), load(gap)
    split = branch["Away"]["After"]
    require(branch["Away"]["Hours"] == 6 and original["Parts"][:split] == branch["Parts"][:split]
            and branch["Parts"][split-1]["Run"]["Next"]["Latest"]["Stage"] == "Ambiguous",
            "branches do not share the same unanswered question")
    # 过期前应重述，过期后先有一次新的普通决定。即使角色还想做同一件事，也得重新获得许可。
    def first_tool(data):
        return data["Parts"][split]["Agent"]["Calls"][0]["Tools"][0]["Name"]
    require(first_tool(original) == "express" and first_tool(branch) == "arrange", "wrong phase after expiry")
    coverage = Counter()
    for path in (offline, life, personal, gap):
        data = load(path)
        checked = audit(data, path != offline)
        run("--replay", path)
        if path != offline:
            coverage.update(checked)
        print(path.name, data["Rounds"], "turns", dict(checked), flush=True)
    require(all(coverage[k] for k in ("start", "revise", "progress", "written", "absence", "trimmed",
                                    "observation", "Continued", "Ambiguous", "Unsupported", "Compound", "blocked")), "coverage lost")
    with TemporaryDirectory() as folder:
        temp = Path(folder)
        prefix, resumed = temp / "first.json", temp / "resumed.json"
        run("--minutes", 115, "--rounds", 6, "--record", prefix)
        run("--resume", prefix, "--rounds", 6, "--record", resumed)
        require(load(resumed) == load(offline), "split run differs from continuous control")
        negative_cases(load(offline), original, temp)
        frequent_reviews(load(offline), temp)
    print("Mind v11 verified: subjective authorship, verified progress, isolation, replay and negative cases.")


if __name__ == "__main__":
    main()
