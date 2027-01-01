"""独立核验自主目标、真实反馈、练习间隔与跨天重演。只使用公开的模拟数据，所有命令移除模型凭据。"""
from copy import deepcopy
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_life_loop import DATA, execute, load, require, ticks, verify_parts
from verify_motivation import verify_mental, verify_usage

BASE = DATA / "purpose"
MINUTE = 600_000_000
DAY = MINUTE * 1440
ACTIVE = ("Pursuing", "Waiting", "Background")
IDENTITY = ("Source", "Topic", "Option", "Target", "Phrase")


def identity(row):
    return tuple(row[k] for k in IDENTITY)


def visible(part):
    # 固定标题只用于核对样例的观察，不把记忆区、便签或自动计划中的短语当作当前机会。
    story = part["Run"]["Events"][0]["Decision"]["Experience"]
    line = next((s for s in reversed(story.splitlines()) if s.startswith("此刻我想得到的做法有：")), "")
    return line.partition("：")[2].removesuffix("。").split("、") if line else []


def toward_zero(value, denominator):
    return abs(value) // denominator * (-1 if value < 0 else 1)


def fade(value, elapsed, duration):
    require(elapsed >= 0, "negative practice age")
    return value - toward_zero(value * min(elapsed, duration), duration)


def verify_feedback(prior, part, memory, policy, *, effective=None):
    p = part["Purpose"]
    now = p["At"]
    life = policy["MemoryDays"] * DAY
    for key in list(memory):
        if now - memory[key]["last"] >= life:
            del memory[key]
    update = p["Update"]
    terminal = prior["Run"]["Events"][-1] if prior else None
    finished = terminal and terminal["Latest"]["Stage"] in ("Completed", "Interrupted", "Declined", "Blocked")
    require(bool(update) == bool(finished), "learning requires a previously verified outcome")
    if update:
        previous = prior["Purpose"]
        report = terminal["Latest"]
        require(update["FromTurn"] == previous["Turn"] and report["Turn"] == previous["Turn"], "original turn")
        require(previous["At"] == update["Decided"] <= update["Settled"] == ticks(terminal["At"]) <= now,
                "decision, settlement or receipt time")
        require(update["Phrase"] in visible(prior), "unobserved prior choice")
        kind = {"Completed": "Succeeded", "Blocked": "NotStarted"}.get(report["Stage"], "Failed")
        require(update["Kind"] == kind, "actual result")
        if kind == "NotStarted":
            require(not any(update[k] for k in ("Reinforced", "Error", "Relief")), "credit before claim")
        else:
            require(report["OperationKey"] > 0, "attempt key missing")
            last = p["Experience"][-1]
            key = identity(last)
            require(last["Phrase"] == update["Phrase"], "wrong opportunity")
            require(any((w["Source"], w["Topic"]) == key[:2] for w in prior["Moment"]["Selected"]), "wrong origin")
            old = memory.pop(key, None)
            estimate = 50 if old is None else 50 + fade(old["estimate"] - 50, now - old["last"], life)
            success = kind == "Succeeded"
            error = 100 * success - estimate
            require(update["Error"] == error, "wrong prediction error")
            new = old or {"attempts": 0, "successes": 0, "routines": {}, "failures": 0}
            new["attempts"] += 1
            new["successes"] += int(success)
            new["estimate"] = estimate + toward_zero(error, 2)
            new["last"] = now
            new["failures"] = 0 if success else min(7, new["failures"] + 1)
            new["retry"] = 0 if success else now + (5 << (new["failures"] - 1)) * MINUTE
            # 当初的情境决定强化哪条习惯。当前情境只决定投影哪一条。
            context = previous["Context"]
            routine = new["routines"].get(context)
            reinforce = success and effective is not False and (
                routine is None or update["Decided"] - routine[2] >= policy["PracticeMinutes"] * MINUTE)
            require(update["Reinforced"] == reinforce, "practice spacing")
            if reinforce or ((not success or effective is False) and routine):
                level = fade(routine[0], now - routine[1], life) if routine else 0
                level = level + (100 - level) * 28 // 100 if reinforce else level // 2
                new["routines"][context] = (level, now, update["Decided"] if reinforce else routine[2])
            memory[key] = new
            if len(memory) > 32:
                del memory[next(iter(memory))]

    require(list(memory) == list(map(identity, p["Experience"])), "phantom experience or eviction")
    for e in p["Experience"]:
        m = memory[identity(e)]
        cue = m["routines"].get(p["Context"])
        require(e["Attempts"] == m["attempts"] and e["Successes"] == m["successes"], "experience counts")
        require(e["LastAt"] == m["last"] and e["RetryAt"] == m["retry"], "result timing")
        require(e["Confidence"] == 50 + fade(m["estimate"] - 50, now - m["last"], life), "confidence")
        require(e["Habit"] == (fade(cue[0], now - cue[1], life) if cue else 0), "habit in wrong context")


def verify_goals(data):
    profile = data["Profile"]
    policy = profile["Planning"]
    needs = {n["Key"]: n for n in profile["Needs"]}
    start = ticks(data["Start"])
    drives = {k: (n["Initial"], start) for k, n in needs.items()}
    memory, goals = {}, {}
    previous = None
    updates = 0

    def internal(key, when):
        amount, since = drives[key]
        period = needs[key]["Rise"]
        return min(100, amount + ((when - since) * 100 // ticks(period) if period else 0))

    for part in data["Parts"]:
        p, m = part["Purpose"], part["Moment"]
        now = m["At"]
        require((p["At"], p["Turn"]) == (now, m["Turn"]), "goal version")
        levels = {n["Key"]: n for n in m["Needs"]}
        cue = "Activated" if m["Feeling"]["Arousal"] >= 55 else (
            "Uneasy" if max(n["Felt"] for n in levels.values()) >= 50 else "Steady")
        require(cue == p["Context"], "wrong perceived context")
        verify_feedback(previous, part, memory, policy)
        update = p["Update"]
        if update:
            updates += 1
            relief = 0
            if update["Kind"] == "Succeeded":
                key = identity(p["Experience"][-1])
                for link in profile["Links"]:
                    if (link["Source"], link["Topic"], link["Option"]) == key[:3] and link["Relief"]:
                        name = link["Need"]
                        amount = internal(name, now)
                        paid = min(amount, link["Relief"])
                        relief += paid
                        drives[name] = (amount - paid, now)
            require(relief == update["Relief"], "wrong subjective relief")
        require(all(n["Internal"] == internal(k, now) for k, n in levels.items()), "drive trajectory")
        story = part["Run"]["Events"][0]["Decision"]["Experience"]
        require(not p["Voice"] or p["Voice"] in story.splitlines(), "goal not shown to person")
        require(not any(k in story for k in ("Confidence", "Habit", "Progress", "RetryAt", "PracticeMinutes",
                                             "Target", "OperationKey", "lc.mind.")), "private diagnosis leaked")

        current = {g["Need"]: g for g in p["Goals"]}
        require(len(current) == len(p["Goals"]) and current.keys() <= needs.keys(), "goals per need")
        leaders = [k for k, g in current.items() if g["Status"] in ("Pursuing", "Waiting")]
        require(leaders == ([p["Focus"]] if p["Focus"] else []), "more than one leading goal")
        due = any(g["Status"] in ACTIVE and g["ReviewAt"] <= now for g in goals.values())
        require(p["Review"] == due, "review happened too soon or too late")
        review = now + policy["ReviewMinutes"] * MINUTE
        for k, goal in current.items():
            require(goal["Current"] == levels[k]["Strength"] and 0 <= goal["Score"] <= 150, "current pressure")
            require(goal["Forecast"] == internal(k, review) * needs[k]["Importance"] // 100, "forecast")
            require(goal["Until"] == goal["Since"] + policy["HorizonDays"] * DAY, "horizon extension")
            old = goals.get(k)
            if old and old["Status"] == "Expired" and now < old["ReviewAt"]:
                require(goal == old, "expired goal changed during cooldown")
                continue
            if not old or old["Status"] not in ACTIVE:
                require(goal["Born"] == p["Turn"] and goal["Since"] == now and goal["Initial"] == goal["Current"],
                        "forged birth")
                require(goal["Score"] >= policy["FormAt"] and goal["Current"] > policy["SettleAt"], "formation")
                require(goal["Progress"] == goal["Setbacks"] == 0, "credit before birth")
                require(goal["ReviewAt"] == min(review, goal["Until"]), "first review")
            else:
                require(all(goal[f] == old[f] for f in ("Born", "Since", "Initial", "Anticipated")), "goal replaced")
                moved = goal["Progress"] - old["Progress"]
                setback = goal["Setbacks"] - old["Setbacks"]
                require(moved in (0, 1) and setback in (0, 1), "large or negative change")
                require(not moved or update and update["Kind"] == "Succeeded", "fictional progress")
                require(not setback or update and update["Kind"] == "Failed", "fictional setback")
                if goal["Status"] in ACTIVE:
                    require(goal["Current"] > policy["SettleAt"] and goal["ReviewAt"] == old["ReviewAt"], "silent close")
                elif goal["Status"] == "Expired":
                    require(now >= goal["Until"] and goal["ReviewAt"] == review, "premature expiration")
                else:
                    require(goal["Status"] == "Eased" and goal["Current"] <= policy["SettleAt"]
                            and goal["ReviewAt"] == 0, "goal not eased")
        require(all(k in current for k, g in goals.items() if g["Status"] in ACTIVE), "goal silently disappeared")
        goals = deepcopy(current)
        for g in goals.values():
            if g["Status"] in ACTIVE and g["ReviewAt"] <= now:
                g["ReviewAt"] = min(review, g["Until"])
        steps = p["Steps"]
        route = p["Route"]
        require(len(steps) <= 6 and len(p["Paths"]) <= 8, "capacity")
        if route in ("Direct", "Prepare", "Learned", "Repeat"):
            require(steps and len(set(steps)) == 1 and visible(part).count(steps[0]) == 1, "unseen or ambiguous plan")
            require((route == "Repeat") == (len(steps) > 1), "step count")
        elif route not in ("Personal", "Paused"):
            require(route in ("Await", "NoGoal", "RetryLater", "Rest") and not steps, "impossible route")
        for path in p["Paths"]:
            require(any(e["Phrase"] == path["First"] and e["Successes"] for e in p["Experience"])
                    and any(e["Phrase"] == path["Next"] and e["Successes"] for e in p["Experience"]),
                    "sequence without evidence")
        previous = part
    return updates


def reject_alterations(data, scratch):
    # 先改不影响语言输入的诊断列，确保重演比较覆盖完整字段。另测续跑绝不能只检查最后一轮。
    p = ("Parts", 1, "Purpose")
    changes = [
        (p + ("Goals", 0, "Born"), 99), (p + ("Goals", 0, "ReviewAt"), 0),
        (p + ("Goals", 0, "Progress"), 88), (p + ("Goals", 0, "Forecast"), 999),
        (p + ("Experience", 0, "Confidence"), 90), (p + ("Experience", 0, "Target"), "elsewhere"),
        (p + ("Experience", 0, "Habit"), 100), (p + ("Experience", 0, "Attempts"), 9),
        (p + ("Update", "Error"), -5), (p + ("Update", "FromTurn"), 88),
        (p + ("Update", "Reinforced"), False), (p + ("Update", "Relief"), 1),
        (p + ("Update", "Decided"), 1000), (p + ("Steps",), ["虚构的做法"]),
        (("Parts", 3, "Purpose", "Paths", 0, "Times"), 6),
        (("Parts", 4, "Purpose", "Review"), False),
        (("Parts", 5, "Run", "Events", -1, "Latest", "OperationKey"), 121),
        (("Parts", -1, "Economy", "Balance"), 1),
        (("Away", "Hours"), 23),
    ]
    tmp = scratch / "altered.json"
    for path, value in changes:
        changed = deepcopy(data)
        obj = changed
        for k in path[:-1]:
            obj = obj[k]
        require(obj[path[-1]] != value, "ineffective mutation")
        obj[path[-1]] = value
        tmp.write_text(json.dumps(changed, ensure_ascii=False), encoding="utf8")
        execute("--replay", tmp, error="与记录不同")
    dest = scratch / "forbidden.json"
    execute("--resume", tmp, "--rounds", 1, "--record", dest, error="与记录不同")
    require(not dest.exists(), "resumed a forged archive")
    return len(changes) + 1


def reject_inputs(scratch):
    dest = scratch / "unwanted.json"
    src = BASE / "offline-away.json"
    cases = [
        (("--away", 0, 1), "仅用于新版"), (("--away", 10, 1), "仅用于新版"),
        (("--away", 1, 0), "仅用于新版"), (("--away", 1, 721), "仅用于新版"),
        (("--baseline", "--away", 1, 1), "仅用于新版"),
        (("--motivation", "--away", 1, 1), "仅用于新版"),
        (("--motivation", "--baseline"), "不能与"),
        (("--motivation", "--profile", BASE / "practice.json"), "不接受"),
        (("--resume", src, "--minutes", 1), "继承"),
        (("--resume", BASE / "offline.json"), "续跑只接收"),
        (("--resume", BASE / "deepseek.json"), "续跑只接收"),
        (("--resume", BASE / "offline-continued.json"), "续跑只接收"),
        (("--resume", DATA / "motivation/offline.json"), "续跑只接收"),
        (("--resume", src, "--rounds", 13), "轮数不合法"),
        # 在原规划协议中触发时限，不受默认环境动作持续时间的影响。
        (("--planning", "--minutes", 1, "--away", 2, 1), "没有到达预定离开"),
    ]
    for args, error in cases:
        execute(*args, "--record", dest, error=error)
        require(not dest.exists(), "invalid command produced output")
    execute("--resume", src, error="必须另存")
    profile = scratch / "profile.json"
    bad = load(BASE / "practice.json")
    bad["Planning"]["SettleAt"] = bad["Planning"]["FormAt"]
    profile.write_text(json.dumps(bad), encoding="utf8")
    execute("--profile", profile, error="参数无效")
    return len(cases) + 2


def main():
    totals = []
    with TemporaryDirectory() as folder:
        tmp = Path(folder)
        for live in (False, True):
            prefix = "deepseek" if live else "offline"
            types = ["", "-away", "-practice", "-continued"]
            if live:
                types.append("-return")
            else:
                types.append("-month")
            for suffix in types:
                path = BASE / f"{prefix}{suffix}.json"
                data = load(path)
                require(data["Source"] == ("DeepSeek" if live else "Offline") and data["Protocol"] == 3, path)
                if not live:
                    fresh = tmp / path.name
                    args = {"": [], "-away": ["--away", 4, 24, "--minutes", 60, "--rounds", 12],
                            "-month": ["--away", 4, 720, "--minutes", 120, "--rounds", 6],
                            "-practice": ["--rounds", 12, "--minutes", 60, "--profile", BASE / "practice.json"],
                            "-continued": ["--resume", BASE / "offline-practice.json", "--rounds", 12]}[suffix]
                    # 第七阶段的原始证据仍按原先定性规划重建。续跑从原档继承协议。
                    execute(*([] if suffix == "-continued" else ["--planning"]), *args, "--record", fresh)
                    require(load(fresh) == data, "independent offline run differs")
                require("自主运行重演一致" in execute("--replay", path), "replay")
                completed = verify_parts(data, allow_in_flight=True)
                verify_mental(data, answered=None)
                learned = verify_goals(data)
                meter = verify_usage(data)
                if suffix == "-practice":
                    require(data["Profile"] == load(BASE / "practice.json"), "wrong practice policy")
                if suffix != "-practice" and not (live and suffix == "-away"):
                    totals.append(meter)  # 两份完整续跑记录都已含各自的前十二轮，只计一次。
                print(f"{path.stem}: decisions={len(data['Parts'])} completed={completed} "
                      f"perceived={learned} calls_in_record={meter[0]} balance={data['Parts'][-1]['Economy']['Balance']}")
                if suffix == "-month":
                    first = data["Parts"][4]["Purpose"]
                    require(len(first["Experience"]) == 1 and first["Update"]["FromTurn"] == 4
                            and first["Experience"][0]["LastAt"] == first["At"], "old experience retained")
                    require(all(g["Status"] == "Expired" for g in first["Goals"] if g["Born"] < 5)
                            and not first["Paths"], "old plans retained after a month")
                if suffix == "-away":
                    after = data["Away"]["After"]
                    before = data["Parts"][after-1]["Purpose"]
                    returned = data["Parts"][after]["Purpose"]
                    require(returned["Review"] and any(g["Born"] < returned["Turn"] for g in returned["Goals"]),
                            "no review or no persistent goal")
                    require(before["Turn"] + 1 == returned["Turn"], "extra decision while away")
                    if live:
                        require(before["Focus"] != returned["Focus"], "recorded change missing")
                        require(completed == learned + 1, "last result credited early")
                if suffix == "-continued":
                    short = load(BASE / f"{prefix}-practice.json")
                    require(data["Parts"][:12] == short["Parts"] and len(data["Parts"]) > 12, "prefix mismatch")
                    if live:
                        successes = [e for e in data["Parts"][-1]["Purpose"]["Experience"] if e["Successes"] >= 2]
                        require(any(e["Confidence"] == 87 and e["Habit"] == 48 for e in successes),
                                "spaced repetition evidence")
                if suffix == "-return":
                    short = load(BASE / "deepseek-away.json")
                    require(data["Parts"][:12] == short["Parts"] and data["Away"] == short["Away"], "away prefix")
                    after = data["Parts"][12:]
                    updates = [p["Purpose"]["Update"] for p in after if p["Purpose"]["Update"]]
                    require(after[0]["Purpose"]["Update"]["FromTurn"] == 12 and
                            sum(u["FromTurn"] == 12 for u in updates) == 1, "pending receipt across resume")
                    require(all(p["Economy"]["Balance"] == short["Parts"][-1]["Economy"]["Balance"] for p in after),
                            "paid twice after resume")
                    repeated = [e for e in after[-1]["Purpose"]["Experience"] if e["Attempts"] == 2]
                    require(len(repeated) == 1 and repeated[0]["Habit"] == 48 and completed == learned,
                            "cross-day habit or feedback lost")
        altered = reject_alterations(load(BASE / "offline-away.json"), tmp)
        invalid = reject_inputs(tmp)
    calls, prompt, completion, hit, miss = map(sum, zip(*totals))
    print(f"Unique recorded calls={calls} prompt={prompt} completion={completion} total={prompt+completion} "
          f"hit={hit} miss={miss} hit_rate={100*hit/prompt:.2f}%")
    print(f"Rejected {altered} altered replays or continuations, {invalid} invalid settings or commands.")
    print("Mind goals, planning, habit and experience verification passed. No online requests.")


if __name__ == "__main__":
    main()
