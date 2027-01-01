"""从空应用重建第六版记录，另按原键重算投入、时限、主观估计和学习归属。全程离线。"""
from collections import Counter
from copy import deepcopy
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_life_loop import DATA, execute, load, require, ticks
from verify_motivation import verify_usage

BASE = DATA / "resumption"
JOBS = DATA / "interruption"
SECOND = 10_000_000
MINUTE = 60 * SECOND
GAP = 2 * SECOND  # 样例的 MindRhythm.Default
VOTES = {
    "Paused": ("pause", "我决定暂时搁下当前行动"),
    "Stopped": ("interrupt", "我决定中断当前行动"),
    "Continued": ("continue", "我决定继续当前行动"),
}
LIFE = ("--minutes", 60, "--start", 89, 0, 1800, "--jobs")
PRACTICE = (*LIFE, JOBS / "long.json")
PAY = ("--minutes", 40, "--start", 44, 119, 60, "--profile", BASE / "profile.json", "--jobs")
# 最后一项是首段的轮数。多段记录从原始参数重建首段，再用 CLI 续接。
OFFLINE = {
    "default": (("--minutes", 30), 10),
    "long": (PRACTICE, 8),
    "quick": ((*LIFE, JOBS / "quick.json"), 8),
    "expiring": ((*PRACTICE, "--away", 2, 2), 4),
    "overdue": ((*PRACTICE, "--away", 2, 3), 4),
    "repeated": ((*PRACTICE, "--away", 2, 1), 11),
    "high": ((*PAY, JOBS / "long.json"), 10),
    "low": ((*PAY, JOBS / "thin.json"), 10),
}
LIVE = {"long": "long", "brief": "brief", "expired": "brief", "high-cost": "brief"}


def decision(part):
    event, = [e for e in part["Run"]["Events"] if e.get("Decision")]
    return event


def reentry(rule, absence):
    base = rule["ReentryCost"]
    return base + base * absence // (absence + rule["RemindMinutes"] * MINUTE)


def reminder(rule, now, last, seen, earlier=0):
    if now >= last:
        return None
    lead = max(GAP, rule["BufferSeconds"] * SECOND)
    delay = rule["RemindMinutes"] * MINUTE * 2 ** min(3, seen)
    due = now + max(GAP, delay * (100 - earlier) // 100)
    return min(due, last - lead if last - lead > now else last)


def check_watch(event, profile, original, away, hold):
    """样例中的在办区间都持续获配。只扣已经结束的搁置，不把离开时长当成投入。"""
    w = event["Watch"]
    f, p, a, b = w["Current"], w["Pulse"], w.get("Pause"), w["Best"]
    policy = profile["Engagement"]
    rule = policy["Resumption"]
    now, latest = ticks(event["At"]), event["Latest"]
    elapsed = now - original["at"]
    require(w["At"] == now and event["Cause"] == w["Cause"] and
            w["FromTurn"] == original["turn"] and latest["OperationKey"] == p["OperationKey"] and
            latest["ActivityId"] == original["id"], "wrong original activity")
    require(0 < p["Effective"] == elapsed - away < p["Expected"] and
            f["Effort"] == p["Expected"] - p["Effective"], "incorrect active time")
    require(p["Passive"] == (latest["Stage"] == "Accepted") and
            (not p["Passive"] or not (p["Engaged"] or p["CanInterrupt"])) and
            (p["CanInterrupt"] or not w["Turn"]), "passive authority")
    persist = profile["Persistence"] // 2
    friction = policy["SwitchCost"] + max(0, persist - persist * elapsed // (4 * MINUTE))
    require(w["Friction"] == friction and w["Margin"] == policy["Margin"], "policy")
    require(w["Width"] >= len(w["Selected"]) == len({(s["Source"], s["Topic"]) for s in w["Selected"]}),
            "attention exceeded")
    for option in [f] + ([b["Other"]] if b else []):
        weight = next((x["TimeWeight"] for x in profile["Criteria"] if x["Need"] == option["Need"]), 24)
        duration = option["Effort"] or 0
        cost = weight * duration // (duration + 30 * MINUTE)
        if hold["Stage"] == "Paused" and option is not f and option["Phrase"] == hold["Phrase"]:
            cost += reentry(rule, now - hold["At"])
            require(duration == hold["Remaining"] and b["Until"] == hold["LatestStart"] + 1, "return window")
        require(cost == option["Cost"] and option["Net"] == option["Benefit"] - cost - option["Risk"],
                "incorrect prospective value")
    if b:
        other = b["Other"]
        wait = f["Effort"]
        require(other["Net"] > 0 and b["Until"] > now + GAP and other["Phrase"] != f["Phrase"], "invalid option")
        expires = b["Until"] <= now + wait
        patience = (1 + (100 - other["Pressure"]) // 4) * MINUTE
        loss = other["Net"] if expires else other["Net"] * wait // (wait + patience)
        require(b["AtRisk"] == expires and b["DelayCost"] == loss and
                b["Advantage"] == loss - f["Net"] - friction, "delay cost")
    if a:
        by = original["at"] + 4 * p["Expected"]
        last = by - f["Effort"]
        require(p["CanInterrupt"] and p["Engaged"] and p["SessionVersion"] == 1 and hold["Stage"] != "Paused"
                and a["FinishBy"] == p["FinishBy"] == by and a["LatestStart"] == last >= now + GAP, "grant")
        duration = b and b["Other"]["Effort"]
        away_for = 2 * GAP + (duration if duration is not None else rule["RemindMinutes"] * MINUTE)
        spare = max(0, last - now - away_for)
        scale = 0 if a["Exclusive"] else 50 if duration is None else 100
        confidence = scale * spare // (spare + rule["BufferSeconds"] * SECOND)
        kept = max(0, f["Net"]) * confidence // 100
        cost = reentry(rule, away_for)
        advantage = None if not b or a["Exclusive"] else b["Advantage"] + kept - cost
        prefer = advantage is not None and advantage > max(b["Advantage"], w["Margin"])
        require((confidence, kept, cost, advantage, prefer) ==
                tuple(a[k] for k in ("Confidence", "Retained", "Reentry", "Advantage", "Preferred")),
                "mispriced pause")
    require(w["PreferSwitch"] == bool(a and a["Preferred"] or b and b["Advantage"] > w["Margin"]),
            "incorrect recommendation")


def check_vote(part, w):
    e = decision(part)
    latest, answer = e["Latest"], e["Decision"]
    code, words = VOTES[latest["Stage"]]
    require(e["Cause"] == "Reconsider" and answer["Turn"] == w["Turn"] and w["At"] == ticks(e["At"]) and
            w["Pulse"]["CanInterrupt"] and w["Pulse"]["OperationKey"] == latest["OperationKey"] and
            w["Voice"] in answer["Experience"] and answer["Interpretation"] is None and
            answer["Intention"] == words and not any(part.get(k) for k in ("Purpose", "Moment", "Valuation", "Revision")),
            "unbound review")
    if code == "pause":
        require(w.get("Pause") and len(part["Run"]["Events"]) == 1, "pause and new action in one answer")
    if part["Agent"]:
        call, = part["Agent"]["Calls"]
        tool, = call["Tools"]
        require(part["Agent"]["View"]["Mode"] == ("resumable" if w.get("Pause") else "engaged")
                and call["Channel"] == "role" and call["Choice"] == tool["Name"] == "weigh" and not call["Text"]
                and json.loads(tool["Arguments"]) == {"choice": code}, "unauthorized tool")
    predicted = "pause" if w.get("Pause", {}).get("Preferred") else "interrupt" if w["PreferSwitch"] else "continue"
    if not part["Agent"]:
        require(code == predicted, "offline decision")
    return code != predicted


def verify(record):
    rule = record["Profile"]["Engagement"]["Resumption"]
    initial = ticks(record["Start"])
    require(record["Protocol"] == 6 and ticks(record["Delivery"]) == initial + record["Initial"]["DeliveryTicks"],
            "missing protocol or wrong stimulus")
    state = dict(Stage="None", FromTurn=0, Turn=0, At=0, OperationKey=0, Phrase="", Saved=0, Remaining=0,
                 FinishBy=0, LatestStart=0, Due=None, Reminders=0, Pauses=0, Away=0)
    counts, away = Counter(), Counter()
    started, completed, learned = {}, {}, set()
    pending, time = None, initial
    for i, part in enumerate(record["Parts"], 1):
        run = part["Run"]
        cycle = decision(part)
        require(cycle["Decision"]["Turn"] == i and run["Turns"] == 1 and
                run["Stop"] in ("TurnLimit", "Horizon"), "missing turn")
        require((part["Agent"] is not None) == (record["Source"] == "DeepSeek"), "mixed channels")
        for event in run["Events"]:
            now, result = ticks(event["At"]), event["Latest"]
            key, stage = result["OperationKey"], result["Stage"]
            require(time <= now <= ticks(run["Now"]) <= ticks(run["Target"]), "time reversal")
            time = now
            if stage in ("Running", "Accepted"):
                started.setdefault(key, dict(at=now, id=result["ActivityId"], turn=result["Turn"]))
            if event.get("Watch"):
                w = event["Watch"]
                check_watch(event, record["Profile"], started[key], away[key], state)
                counts["watch" if w["Turn"] else "local"] += 1
                if w["Turn"]:
                    require(pending is None and w["Turn"] == i + 1, "multiple open reviews")
                    pending = w
            if event.get("Decision"):
                counts["turns"] += 1
                require((pending is not None) == (stage in VOTES), "vote without a window")
                if pending:
                    if check_vote(part, pending):
                        counts["different"] += 1
                    counts[stage] += 1
                if state["Due"] is not None and now >= state["Due"]:
                    require(state["Stage"] == "Paused" and now <= state["LatestStart"] and
                            state["Phrase"] in event["Decision"]["Experience"], "reminder not delivered")
                    state["Reminders"] += 1
                    state["Due"] = reminder(rule, now, state["LatestStart"], state["Reminders"])
                if stage == "Paused":
                    a = pending["Pause"]
                    same = state["OperationKey"] == key
                    require(state["Stage"] != "Paused" and (not same or state["Stage"] == "Resumed"), "nested pause")
                    state = dict(Stage=stage, FromTurn=started[key]["turn"], Turn=i, At=now, OperationKey=key,
                                 Phrase=pending["Current"]["Phrase"], Saved=pending["Pulse"]["Effective"],
                                 Remaining=pending["Current"]["Effort"], FinishBy=a["FinishBy"],
                                 LatestStart=a["LatestStart"], Due=reminder(rule, now, a["LatestStart"], 0),
                                 Reminders=state["Reminders"] if same else 0,
                                 Pauses=state["Pauses"] + 1 if same else 1, Away=away[key])
                pending = None
            if key and state["OperationKey"] == key:
                require(result["ActivityId"] == started[key]["id"], "wrong activity")
                if stage in ("Resumed", "Expired", "Discarded", "Changed"):
                    require(state["Stage"] == "Paused" and
                            (stage == "Expired") == (now > state["LatestStart"]), "invalid release time")
                    away[key] += now - state["At"]
                    state.update(Stage=stage, At=now, Turn=result["Turn"], Away=away[key], Due=None)
                    counts[stage] += 1
                    if stage == "Resumed":
                        require(event.get("Decision") and result["Turn"] == i and
                                state["Phrase"] in event["Decision"]["Experience"], "implicit recovery")
                if stage in ("Completed", "Stopped"):
                    require(state["Stage"] == "Resumed", "unearned outcome")
                    if stage == "Completed":
                        used = state["Saved"] + state["Remaining"]
                        require(now - started[key]["at"] - away[key] == used and now <= state["FinishBy"],
                                "elapsed time substituted for business effort")
                    state.update(Stage=stage, At=now)
            if stage == "Completed" and key in started:
                origin = started[key]["turn"]
                require(origin not in completed, "duplicate completion")
                completed[origin] = (started[key]["at"], now, now - started[key]["at"] - away[key])
        require(state == part["Resumption"], (i, "pause ledger mismatch", state, part["Resumption"]))
        time = ticks(run["Now"])
        wallet = part["Economy"]
        require(wallet["Balance"] + wallet["Treasury"] == 10000 and
                wallet["Balance"] == sum(t["Fen"] for t in wallet["Recent"]), "unbalanced settlement")
        lesson = part.get("Purpose", {}).get("Update")
        gain = part.get("Valuation", {}).get("Received")
        if gain:
            origin = gain["FromTurn"]
            require(origin not in learned and origin in completed and lesson["FromTurn"] == origin and
                    (lesson["Decided"], lesson["Settled"], gain["EffortTicks"]) == completed[origin] and
                    any(t["At"] == lesson["Settled"] and t["Fen"] == gain["Delta"] for t in wallet["Recent"]),
                    "income attributed to another attempt")
            learned.add(origin)
    require(not pending or run["Next"]["Mode"] == "Reconsider", "missing pending decision")
    return counts


def contrast(records):
    high, low = [records["offline-" + k]["Parts"] for k in ("high", "low")]
    require(records["offline-high"]["Profile"] == records["offline-low"]["Profile"] == load(BASE / "profile.json"),
            "pay contrast profile")
    for items, expected in [(high, "Paused"), (low, "Stopped")]:
        watch = items[6]["Run"]["Events"][-1]["Watch"]
        require(watch["Pulse"]["Effective"] == 711 * SECOND and watch["At"] == ticks("09:31:00") and
                decision(items[7])["Latest"]["Stage"] == expected, "pay contrast")
    require(high[-1]["Resumption"]["Stage"] == "Resumed" and low[-1]["Resumption"]["Stage"] == "None" and
            high[-1]["Economy"]["Balance"] == low[-1]["Economy"]["Balance"] == 0, "unearned payment")
    for name, pauses, away in (("long", 1, 4), ("quick", 1, 4), ("repeated", 4, 4097)):
        rows = records["offline-" + name]["Parts"]
        final = rows[-1]
        h = final["Resumption"]
        lessons = [p["Purpose"]["Update"] for p in rows if p.get("Purpose", {}).get("Update") and
                   p["Purpose"]["Update"]["FromTurn"] == 1]
        require(h["Stage"] == "Completed" and h["Pauses"] == pauses and h["Away"] == away * SECOND and
                len(lessons) == 1 and lessons[0]["Settled"] == h["At"] and
                final["Economy"]["Skills"][0]["Level"] == 1, "training counted incorrectly")
    for name, before in (("expiring", True), ("overdue", False)):
        p = records["offline-" + name]["Parts"][2]
        h = p["Resumption"]
        require(h["Stage"] == "Expired" and (h["At"] < h["FinishBy"]) == before and
                h["At"] > h["LatestStart"] and "错过" in decision(p)["Decision"]["Experience"] and
                p["Economy"]["Skills"][0]["Level"] == 0, "expired effort reused")

    # 这些断言描述已归档的实际行为，不规定新模型必须怎么选。同一工作条件下只改变重新投入的个人成本。
    left, right = records["deepseek-brief"], records["deepseek-high-cost"]
    changed = deepcopy(left["Profile"])
    changed["Engagement"]["Resumption"]["ReentryCost"] = 20
    require(right["Profile"] == changed == load(BASE / "high-cost.json") and
            right["Jobs"] == left["Jobs"] and right["Initial"] == left["Initial"] and
            right["Minutes"] == left["Minutes"] and "Away" not in right, "cost comparison changed conditions")
    a, b = left["Parts"], right["Parts"]
    require(all(decision(a[i]) == decision(b[i]) for i in (0, 1)), "different initial choice")
    x, y = [parts[1]["Run"]["Events"][-1]["Watch"] for parts in (a, b)]
    require(all(x[k] == y[k] for k in x if k not in ("PreferSwitch", "Voice", "Pause")) and
            all(x["Pause"][k] == y["Pause"][k] for k in x["Pause"]
                if k not in ("Reentry", "Advantage", "Preferred")) and
            (x["Pause"]["Advantage"], y["Pause"]["Advantage"]) == (12, -4) and
            x["Pause"]["Preferred"] and not y["Pause"]["Preferred"], "cost or opportunity drift")
    receipt, = b[-1]["Economy"]["Recent"]
    require(decision(a[2])["Latest"]["Stage"] == "Paused" and decision(b[2])["Latest"]["Stage"] == "Continued"
            and all(p["Resumption"]["Stage"] == "None" for p in b) and receipt["At"] == ticks("09:03:02") and receipt["Fen"] == 1200
            and b[3]["Valuation"]["Received"]["FromTurn"] == 2 and b[-1]["Message"]["Answer"], "cost contrast")

    for key, (remaining, away, stage) in {"long": (2342, 623, "Continued"), "brief": (122, 304, "Stopped"),
                                          "expired": (122, 3602, "Expired")}.items():
        d = records["deepseek-" + key]
        parts, final = d["Parts"], d["Parts"][-1]
        require(d["Profile"] == load(BASE / "profile.json") and d["Jobs"] == load(JOBS / (LIVE[key] + ".json"))
                and d["Initial"] == dict(DryMinutes=44, AwakeMinutes=119, DeliveryTicks=MINUTE), "live conditions")
        early, h = parts[2]["Resumption"], final["Resumption"]
        require(early["Stage"] == "Paused" and early["FromTurn"] == 2 and
                early["Saved"] == 58 * SECOND and early["Remaining"] == remaining * SECOND and
                early["OperationKey"] == h["OperationKey"] and h["Away"] == away * SECOND, "live progress")
        require(final["Message"]["Read"] and final["Message"]["Answer"], "missing intermediate action")
        feedback = [p["Valuation"]["Received"] for p in parts if p.get("Valuation", {}).get("Received")]
        payments = final["Economy"]["Recent"]
        require(all(x["Fen"] == 1200 for x in payments), "different wage")
        if key == "expired":
            fresh = parts[3]
            require(d["Away"] == {"After": 3, "Hours": 1} and h["Stage"] == stage and h["At"] > h["FinishBy"] and
                    "错过" in decision(fresh)["Decision"]["Experience"] and not fresh["Economy"]["Recent"] and
                    [x["FromTurn"] for x in feedback] == [14, 16] and len(payments) == 2 and
                    final["Valuation"]["Readings"][0]["Transition"] == "Reached", "stale credit")
            for turn, payment in zip((14, 16), payments):
                p = parts[turn - 1]
                end = p["Run"]["Events"][-1]
                require(end["Latest"]["OperationKey"] != h["OperationKey"] and end["Latest"]["Stage"] == "Completed"
                        and ticks(end["At"]) == payment["At"] == ticks(decision(p)["At"]) + 3 * MINUTE, "fresh effort")
        else:
            recalled, = [i for i, p in enumerate(parts) for e in p["Run"]["Events"] if e["Cause"] == "Return"]
            vote = decision(parts[recalled + 1])
            require(parts[recalled]["Run"]["Events"][-1]["Watch"]["PreferSwitch"] is False and
                    vote["At"] == "09:06:00" and vote["Latest"]["Stage"] == stage and
                    h["Reminders"] == 1 and h["Stage"] == "Completed" and h["FromTurn"] == 2 and
                    len(payments) == len(feedback) == 1 and feedback[0]["FromTurn"] == 2 and
                    feedback[0]["EffortTicks"] == (remaining + 58) * SECOND and
                    h["At"] == payments[0]["At"] == ticks("09:00:02") + feedback[0]["EffortTicks"] + h["Away"],
                    "incorrect return or attribution")
            proposals = [decision(p)["Latest"]["Stage"] for p in parts]
            require(proposals[h["Turn"] - 2:h["Turn"]] == ["Proposed", "Resumed"], "missing fresh confirmation")

    # 第十七轮仍由角色决定是否再次搁置，首选与实际表态都要能从原记录中复核。
    parts = records["deepseek-long"]["Parts"]
    watch = parts[15]["Run"]["Events"][-1]["Watch"]
    require(watch["Turn"] == 17 and watch["Pause"]["Preferred"] and watch["Pause"]["Advantage"] == 6 and
            decision(parts[16])["Latest"]["Stage"] == "Continued", "second divergence")


def rebuild(key, data, tmp):
    args, count = OFFLINE[key]
    cuts = [1, 2, 3, 4, count] if key == "long" else [count]
    for n in cuts:
        path = tmp / f"{key}-{n}.json"
        execute("--resumable", *args, "--rounds", n, "--record", path)
        require(load(path)["Parts"] == data["Parts"][:n], (key, n, "prefix drift"))
        if n < data["Rounds"]:
            joined = tmp / f"{key}-joined-{n}.json"
            execute("--resume", path, "--rounds", data["Rounds"] - n, "--record", joined)
            path = joined
        require(load(path) == data, (key, n, "rebuild or continuation drift"))


def reject(records, tmp):
    bad, output = tmp / "changed.json", tmp / "unexpected.json"

    def write(data):
        bad.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")

    changes = [
        (lambda p: p[0]["Run"]["Events"][-1]["Watch"]["Pulse"], "SessionVersion"),
        (lambda p: p[0]["Run"]["Events"][-1]["Watch"]["Pause"], "Advantage"),
        (lambda p: p[0]["Run"]["Events"][-1]["Watch"]["Pause"], "Confidence"),
        (lambda p: p[1]["Resumption"], "OperationKey"),
        (lambda p: p[1]["Resumption"], "Saved"),
        (lambda p: p[1]["Resumption"], "Remaining"),
        (lambda p: p[1]["Resumption"], "LatestStart"),
        (lambda p: p[1]["Resumption"], "FinishBy"),
        (lambda p: p[1]["Resumption"], "Due"),
        (lambda p: p[2]["Resumption"], "Reminders"),
        (lambda p: p[3]["Resumption"], "Away"),
        (lambda p: p[3]["Resumption"], "Pauses"),
        (lambda p: p[3]["Resumption"], "FromTurn"),
        (lambda p: decision(p[3])["Latest"], "ActivityId"),
        (lambda p: p[6]["Purpose"]["Update"], "FromTurn"),
    ]
    for select, field in changes:
        d = deepcopy(records["offline-long"])
        select(d["Parts"])[field] += 1
        write(d)
        execute("--replay", bad, error="与记录不同")
    execute("--resume", bad, "--rounds", 1, "--record", output, error="与记录不同")
    for index, edit, message in (
        (2, lambda p: p["Agent"]["Calls"][0]["Tools"][0].update(Arguments='{"choice":"resume"}'), "第 3 轮"),
        (2, lambda p: p["Agent"]["Calls"][0].update(InputHash="0" * 64), "不能复用旧回答"),
        (14, lambda p: p["Valuation"]["Received"].update(FromTurn=14), "与记录不同"),
    ):
        d = deepcopy(records["deepseek-brief"])
        edit(d["Parts"][index])
        write(d)
        execute("--replay", bad, error=message)
    d = deepcopy(records["offline-quick"])
    d["Protocol"] = 5
    write(d)
    execute("--replay", bad, error="协议、来源或分段无效")
    for field, limits in {"RemindMinutes": (0, 61), "ReentryCost": (-1, 41), "BufferSeconds": (0, 601)}.items():
        for value in limits:
            profile = load(BASE / "profile.json")
            profile["Engagement"]["Resumption"][field] = value
            write(profile)
            execute("--profile", bad, "--record", output, error="角色倾向与实际感知端口不匹配")
    execute("--adaptive", "--profile", BASE / "profile.json", "--record", output, error="只接受第五版")
    execute("--adaptive", "--valuation", "--record", output, error="不能与其他历史模式")
    execute("--resume", BASE / "deepseek-long.json", "--rounds", 1, "--record", output, error="续跑只接收")
    require(not output.exists(), "a rejected continuation or configuration produced a record")
    return len(changes) + 4


def main():
    records, meters, online = {}, [], Counter()
    with TemporaryDirectory() as folder:
        tmp = Path(folder)
        for live, names in ((False, OFFLINE), (True, LIVE)):
            for name in names:
                key = ("deepseek-" if live else "offline-") + name
                path = BASE / (key + ".json")
                data = records[key] = load(path)
                require(data["Source"] == ("DeepSeek" if live else "Offline"), "source")
                require("重演一致" in execute("--replay", path), "replay")
                result = verify(data)
                meters.append(verify_usage(data))
                if live:
                    online.update(result)
                else:
                    rebuild(name, data, tmp)
                print(key, dict(result))
        contrast(records)
        require(online["watch"] == 8 and online["different"] == 2, "unexpected archived decisions")
        altered = reject(records, tmp)
    calls, prompt, completion, hit, miss = map(sum, zip(*meters))
    print("DeepSeek archived decisions", dict(online))
    print(f"Unique calls={calls} prompt={prompt} completion={completion} hit={hit} miss={miss} rate={hit/prompt:.2%}")
    print(f"PASS {len(records)} replays, {len(OFFLINE)} rebuilds, 5 continuations, {altered} forged records, "
          "a divergent prefix and 9 invalid inputs rejected. No online requests.")


if __name__ == "__main__":
    main()
