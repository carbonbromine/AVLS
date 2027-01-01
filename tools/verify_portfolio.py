"""逐轮重建多项未完投入、遗忘、提醒与排程。另从新应用重演，并用相同输入重做离线对照。"""
from collections import Counter
from copy import deepcopy
from itertools import permutations
import json
from pathlib import Path
import re
from tempfile import TemporaryDirectory

from verify_life_loop import DATA, execute, load, require, ticks
from verify_motivation import verify_usage
from verify_resumption import GAP, MINUTE, SECOND, VOTES, check_vote, decision, reentry, reminder

BASE = DATA / "portfolio"
LONG = DATA / "interruption" / "long.json"


def config(name):
    return BASE / f"{name}.input.json"


def personal(profile):
    return ("--start", 44, 119, 120, "--minutes", 90, "--projects", config("personal-projects"),
            "--profile", config(profile))


# 每段最多十二轮。第四段到达时间界限，剩余预算不能变成虚构的决定。
OFFLINE = {
    "default": (("--portfolio", "--minutes", 50), 1),
    "competition": (personal("interests"), 4),
    "fleeting": (personal("short-memory"), 2),
    "narrow": (personal("one-at-a-time"), 2),
    "absent": ((*personal("interests"), "--away", 6, 1), 1),
    "retentive": ((*personal("persistent"), "--away", 6, 1), 1),
}
LIVE = {
    "live-personal": ("interests", "personal-projects", 44, 119, 120, 28),
    "live-work": ("professional", "work-projects", 44, 119, 180, 24),
    "live-pair": ("professional", "work-projects", 0, 0, 240, 21),
    "live-forgotten": ("brief", "work-projects", 0, 0, 240, 22),
    "live-recalled": ("rising", "work-projects", 0, 0, 240, 22),
}


def key(item):
    return item["Work"]["OperationKey"]


def rank_key(t):
    return (t["Cue"] == "Confirm", t["Cue"] == "Recall" and t["Dormant"], bool(t["Cue"]),
            t["Priority"], -t["Work"]["LatestStart"], -t["Work"]["FromTurn"])


def check_rank(rule, now, rows, width, held):
    policy = rule["Portfolio"]
    require(len(rows) == len(held) <= policy["Capacity"] and set(map(key, rows)) == set(held), "missing item")
    require(rows == sorted(rows, key=rank_key, reverse=True), "incorrect priority order")
    free = min(width, policy["RecallWidth"])
    for item in rows:
        work, last, interference, net = held[key(item)]
        require(work == item["Work"] and (last, interference, net) ==
                (item["RecalledAt"], item["Interference"], item["Value"]), "invented progress or rehearsal")
        age = now - last
        half = policy["RetentionMinutes"] * MINUTE * (4 + min(work["Reminders"], 4)) // 4
        strength = (100 - 4 * interference) * half // (half + age)
        dormant = strength < policy["RecallThreshold"]
        slack = work["LatestStart"] - now
        left = work["Remaining"]
        urgency = 60 * left // (left + max(0, slack - rule["BufferSeconds"] * SECOND))
        cost = reentry(rule, now - work["At"])
        score = (item["Pressure"] // 2 + urgency + min(40, max(-30, net)) + strength // 5 +
                 min(20, age // MINUTE) + item["Commitment"] - cost)
        cue = item["Cue"]
        require(cue in ("", "Due", "Confirm", "Recall", "Need", "Schedule") and
                (cue != "Due" or not dormant and work["Due"] is not None and work["Due"] <= now) and
                (cue != "Need" or item["Pressure"] >= 60), "invalid cue")
        recalled = free > 0 and slack >= 0 and (not dormant or bool(cue))
        free -= recalled
        require(age >= 0 and item["Commitment"] in (0, 8) and 0 <= item["Pressure"] <= 100 and
                (strength, dormant, urgency, cost, score, recalled) ==
                tuple(item[k] for k in ("Strength", "Dormant", "Urgency", "Reentry", "Priority", "Recalled")),
                "memory, pressure or recall differs")


def schedule(rule, options, ready, reserve=0):
    """用排列而非生产递推遍历所有有序子集。同分保留更多事项，然后使用回忆排序。"""
    winner, best = [], (0, 0)
    horizon = rule["RemindMinutes"] * MINUTE
    for count in range(1, len(options) + 1):
        for order in permutations(options, count):
            steps, at = [], ready
            for t in order:
                w = t["Work"]
                if at > w["LatestStart"]:
                    break
                value = max(1, 40 + t["Priority"] + t["Reentry"] - reentry(rule, at - w["At"]))
                worth = max(1, value * horizon // (horizon + at - ready))
                steps.append(dict(OperationKey=key(t), Start=at, Finish=at + w["Remaining"], Worth=worth))
                at += w["Remaining"] + GAP + w["Remaining"] * reserve // 100
            else:
                score = (sum(s["Worth"] for s in steps), count)
                if score > best:
                    winner, best = steps, score
    return winner


def check_window(rule, part, turn, watching, held):
    e = decision(part)
    now, reply, frame = ticks(e["At"]), e["Decision"], part["Portfolio"]["Last"]
    require((frame["Turn"], reply["Turn"], frame["At"], frame["Watching"]) ==
            (turn, turn, now, watching is not None), "stale portfolio")
    check_rank(rule, now, frame["Ranked"], (watching or part["Moment"])["Width"], held)
    by_key = {key(t): t for t in frame["Ranked"]}
    visible, reminded = [], []
    require(not re.search(r"lc\.|OperationKey|SessionVersion|ActivityId|FromTurn|LatestFirst|RecallThreshold|"
                          r"RecalledAt|优先分|需要唤回|组合提醒", reply["Experience"]), "director metadata in role view")
    if reply["Interpretation"]:
        query = reply["Interpretation"]["Input"]
        require(set(query) == {"Utterance", "HasWords", "Options", "Clarifying"} and
                all(set(o) == {"Phrase", "NeedsWords"} and o["Phrase"] in reply["Experience"] for o in query["Options"]),
                "privileged semantic input")
        # 这些样本的各项目做法互异。原话可以提到过去的进度，候选集却只能包含本轮看清的做法。
        names = {o["Phrase"] for o in query["Options"]}
        require([k for k, t in by_key.items() if t["Work"]["Phrase"] in names] == frame["Visible"],
                "pending work leaked into interpreter choices")
    for k, t in by_key.items():
        w = t["Work"]
        name = w["Phrase"]
        story = reply["Experience"]
        if f"没做完的“{name}”。已做" in story:
            require(t["Recalled"], "offered dormant work")
            visible.append(k)
        if t["Recalled"] and (t["Cue"] in ("Due", "Recall", "Schedule", "Need") or
                              w["Due"] is not None and w["Due"] <= now):
            require(f"没做完的“{name}”" in story, "inaudible reminder")
            reminded.append(k)
        if f"我决定放弃搁置的「{name}」" in story:
            require(k in visible and not watching and not reply["Verifying"], "unbound discard")
    require((visible, reminded) == (frame["Visible"], frame["Reminded"]), "visibility or reminder mismatch")
    options = [by_key[k] for k in visible]
    strategy = part.get("Reflection", {}).get("Last", {})
    reserve = strategy.get("Reserve", 0)
    order = schedule(rule, options, now + (GAP if watching else 0), reserve)
    missed = [k for k in visible if all(k != s["OperationKey"] for s in order)]
    latest = check = later = None
    if len(order) > 1:
        latest = order[0]["Start"] + min(held[s["OperationKey"]][0]["LatestStart"] - s["Start"] for s in order)
        last = latest - GAP
        warning = last - rule["BufferSeconds"] * SECOND
        check = warning if warning > now else last if last > now else None
    if watching:
        pulse = watching["Pulse"]
        if pulse["Engaged"] and pulse["Expected"] is not None and pulse["Effective"] is not None:
            remaining = pulse["Expected"] - pulse["Effective"]
            later = schedule(rule, options, now + remaining + remaining * reserve // 100, reserve)
    require((order, missed, latest, check, later) ==
            tuple(frame[k] for k in ("Order", "Missed", "LatestFirst", "ReviewAt", "AfterCurrent")),
            "unfeasible or inferior order")
    # 先消费已经看见的线索，再分派本人决定。一条未中选的到期提醒不能顺带续期。
    for k, (work, last, interference, net) in held.items():
        if k in reminded:
            n = work["Reminders"] + 1
            work = dict(work, Reminders=n, Due=reminder(rule, now, work["LatestStart"], n, strategy.get("Earlier", 0)))
            held[k] = (work, now, 0, net)
        else:
            held[k] = (work, last, min(12, interference + 1), net)
    return frame

def verify(record, protocol=7):
    policy = record["Profile"]["Engagement"]["Resumption"]
    capacity = policy["Portfolio"]["Capacity"]
    require(record["Protocol"] == protocol and ticks(record["Delivery"]) - ticks(record["Start"]) ==
            record["Initial"]["DeliveryTicks"], "protocol or delivery")
    gaps = [record.get("Away", {})] + (record.get("MoreAway", []) if protocol >= 9 else [])
    started, held, returned, completed = {}, {}, {}, {}
    away, counts = Counter(), Counter()
    trail, watch = [], None
    time = ticks(record["Start"])
    for turn, part in enumerate(record["Parts"], 1):
        run, group = part["Run"], part["Portfolio"]
        end = ticks(run["Now"])
        require(run["Turns"] == 1 and run["Stop"] in ("Horizon", "TurnLimit") and
                end == group["At"] <= ticks(run["Target"]) and group["Capacity"] == capacity and
                bool(part["Agent"]) == (record["Source"] == "DeepSeek"), "wrong window")
        for e in run["Events"]:
            now, r = ticks(e["At"]), e["Latest"]
            k, stage = r["OperationKey"], r["Stage"]
            require(time <= now <= end, "time reversal")
            time = now
            if stage in ("Running", "Accepted"):
                require(k not in held and k not in completed, "ghost progress")
                started.setdefault(k, (r["Turn"], now, r["ActivityId"]))
            if e["Cause"] == "Expired":
                # 后台过期时 Latest 仍有可能指向正常工作的前台。按最早截止的独立保留凭据核对。
                gone = min(held, key=lambda x: (held[x][0]["LatestStart"], x))
                w = held.pop(gone)[0]
                require(now == w["LatestStart"] + 1 or
                        (now > w["LatestStart"] and any(g.get("After") == turn - 1 for g in gaps)),
                        "late or premature expiry")
                away[gone] += now - w["At"]
                trail.append(dict(w, Stage="Expired", At=now, Turn=0, Away=away[gone], Due=None))
                counts["expired"] += 1
            if e.get("Watch"):
                m = e["Watch"]
                p = m["Pulse"]
                original, at, identity = started[k]
                require(p["OperationKey"] == k and m["FromTurn"] == original and m["At"] == now and
                        r["ActivityId"] == identity and p["Effective"] == now - at - away[k] and
                        m["Current"]["Effort"] == p["Expected"] - p["Effective"], "unearned progress")
                require(len(held) < capacity or not m.get("Pause"), "overflow")
                best = m["Best"]
                if best:
                    other = best["Other"]
                    patience = (1 + (100 - other["Pressure"]) // 4) * MINUTE
                    wait = m["Current"]["Effort"]
                    if not (p["Engaged"] or p["Passive"]):
                        wait = max(wait, record["Profile"]["Engagement"]["ReviewMinutes"] * MINUTE)
                    at_risk = (p["Engaged"] or p["Passive"]) and best["Until"] <= now + wait
                    delay = other["Net"] if at_risk else other["Net"] * wait // (wait + patience)
                    reversals = best.get("Reversals", 0)
                    if reversals:
                        require(not at_risk and 1 <= reversals <= 4 and k in returned and
                                "又接了回来" in m["Voice"], "applied unrelated switch history")
                        counts["discounts"] += 1
                    require(best["AtRisk"] == at_risk and best["DelayCost"] == delay // (1 + reversals) and
                            best["Advantage"] == best["DelayCost"] - m["Current"]["Net"] - m["Friction"],
                            "wrong delay cost")
                counts["watch" if m["Turn"] else "local"] += 1
                if m["Turn"]:
                    require(watch is None and m["Turn"] == turn + 1, "multiple open reviews")
                    watch = m
            if e.get("Decision"):
                counts["turns"] += 1
                require((watch is not None) == (stage in VOTES), "vote without review")
                if watch and check_vote(part, watch):
                    counts["different"] += 1
                frame = check_window(policy, part, turn, watch, held)
                counts["joint"] += len(frame["Order"]) >= 2
                counts["dormant"] += any(t["Dormant"] for t in frame["Ranked"])
                if stage == "Paused":
                    a, pulse = watch["Pause"], watch["Pulse"]
                    base = returned.pop(k, {})
                    original, at, identity = started[k]
                    require(k not in held and len(held) < capacity and pulse["Engaged"] and
                            pulse["FinishBy"] == a["FinishBy"] == at + 4 * pulse["Expected"] and
                            pulse["SessionVersion"] == 1 and r["ActivityId"] == identity, "invalid pause")
                    left = pulse["Expected"] - pulse["Effective"]
                    limit = a["FinishBy"] - left
                    require(limit == a["LatestStart"] >= now + GAP, "missing time to resume")
                    w = dict(Stage=stage, FromTurn=original, Turn=turn, At=now, OperationKey=k,
                             Phrase=watch["Current"]["Phrase"], Saved=pulse["Effective"], Remaining=left,
                             FinishBy=a["FinishBy"], LatestStart=limit, Due=reminder(policy, now, limit, 0,
                             part.get("Reflection", {}).get("Last", {}).get("Earlier", 0)),
                             Reminders=base.get("Reminders", 0), Pauses=base.get("Pauses", 0) + 1, Away=away[k])
                    held[k] = (w, now, 0, watch["Current"]["Net"])
                    trail.append(w)
                    counts["paused"] += 1
                if stage in ("Resumed", "Discarded"):
                    require(k in frame["Visible"] and now <= held[k][0]["LatestStart"] and r["Turn"] == turn and
                            started[k][2] == r["ActivityId"], "wrong recovery")
                    w = held.pop(k)[0]
                    away[k] += now - w["At"]
                    trail.append(dict(w, Stage=stage, At=now, Turn=turn, Away=away[k], Due=None))
                    if stage == "Resumed":
                        returned[k] = trail[-1]
                        counts["resumed"] += 1
                watch = None
            if stage in ("Completed", "Stopped") and k in returned:
                prior = returned.pop(k)
                if stage == "Completed":
                    require(now - started[k][1] - away[k] == prior["Saved"] + prior["Remaining"] and
                            now <= prior["FinishBy"], "counted absence as work")
                    counts["finished"] += 1
                trail.append(dict(prior, Stage=stage, At=now))
            if stage == "Completed" and k in started:
                require(k not in completed and k not in held, "duplicate business outcome")
                completed[k] = (now, now - started[k][1] - away[k])
        require(group["Recent"] == trail[-16:], (turn, "receipt log differs"))
        # 此时的 Pending 还没真正表态，注意宽度可能随身体或情绪改变。只对已消费窗口强制独立核宽。
        check_rank(policy, end, group["Pending"], sum(t["Recalled"] for t in group["Pending"]), held)
        counts["max"] = max(counts["max"], len(held))
        counts["visible"] = max(counts["visible"], len(group["Last"]["Visible"]))
        time = end
        wallet = part["Economy"]
        require(wallet["Balance"] + wallet["Treasury"] == 10000 and
                wallet["Balance"] == sum(x["Fen"] for x in wallet["Recent"]), "unearned payment")
        gain = (part.get("Valuation") or {}).get("Received")
        if gain:
            source, = [k for k in completed if started[k][0] == gain["FromTurn"]]
            require(completed[source][1] == gain["EffortTicks"] and
                    (completed[source][0], gain["Delta"]) in [(r["At"], r["Fen"]) for r in wallet["Recent"]],
                    "wrong attribution")
        done = part["Projects"]["Finished"]
        require(len(done) == len({r["Id"] for r in done}) == len({r["OperationKey"] for r in done}), "paid twice")
        for result in done:
            item, = [x for x in record["Projects"] if x["Id"] == result["Id"]]
            require(item["Minutes"] * MINUTE == result["Effort"] and completed[result["OperationKey"]] ==
                    (result["At"], result["Effort"]) and item["Id"] not in part["Projects"]["Offered"],
                    "wrong project receipt")
    return counts


def compare(records, counts):
    def single_change(left, right, field):
        x, y = records[left], records[right]
        for k in ("Minutes", "Initial", "Projects", "Jobs", "Away"):
            require(x.get(k) == y.get(k), (left, right, k))
        profile = deepcopy(x["Profile"])
        original, variant = (p["Engagement"]["Resumption"]["Portfolio"] for p in (profile, y["Profile"]))
        require(original[field] != variant[field], "identical treatment")
        original[field] = variant[field]
        require(profile == y["Profile"], "additional profile changes")

    single_change("competition", "fleeting", "RetentionMinutes")
    single_change("competition", "narrow", "RecallWidth")
    single_change("absent", "retentive", "RetentionMinutes")
    single_change("live-pair", "live-forgotten", "RetentionMinutes")
    full = records["competition"]["Parts"]
    frames = [p["Portfolio"]["Last"] for p in full]
    require(counts["competition"]["max"] == counts["fleeting"]["max"] == counts["narrow"]["max"] == 3 and
            counts["narrow"]["visible"] == 1 and counts["competition"]["visible"] == 2 and
            counts["fleeting"]["dormant"] > 0 and not counts["competition"]["dormant"], "lost contrast")
    require(counts["competition"]["discounts"] == 2 and len(full) > 36 and full[-1]["Run"]["Stop"] == "Horizon" and
            any(f["Order"] and f["Order"][0]["OperationKey"] != f["Visible"][0] and
                next(t["Priority"] for t in f["Ranked"] if key(t) == f["Order"][0]["OperationKey"]) <
                next(t["Priority"] for t in f["Ranked"] if key(t) == f["Visible"][0]) for f in frames) and
            any(f["AfterCurrent"] is not None and len(f["AfterCurrent"]) < len(f["Order"]) for f in frames),
            "no scheduling tradeoff")
    require(any(v["Cause"] == "Schedule" and v.get("Watch") and ticks(v["At"]) == frame["ReviewAt"]
                for p, frame in zip(full, frames) for v in p["Run"]["Events"]), "no joint warning")
    for name in ("absent", "retentive"):
        item, = records[name]["Parts"][6]["Portfolio"]["Last"]["Ranked"]
        require(item["Cue"] == "Need" and item["Recalled"] and item["Dormant"] == (name == "absent"),
                "need cue did not retrieve a weak memory")
    good, weak = (records[k]["Parts"] for k in ("live-pair", "live-forgotten"))
    require(good[5]["Portfolio"]["Recent"] == weak[5]["Portfolio"]["Recent"] and
            len(good[5]["Portfolio"]["Pending"]) == 2 and counts["live-pair"]["joint"] > 0 and
            not counts["live-forgotten"]["joint"] and counts["live-forgotten"]["dormant"] > 0 and
            good[-1]["Economy"]["Balance"] == 1200 and weak[-1]["Economy"]["Balance"] == 0 and
            good[-1]["Projects"]["Finished"] == weak[-1]["Projects"]["Finished"] and
            len(weak[-1]["Portfolio"]["Pending"]) == 1, "live outcome mismatch")
    again = records["live-recalled"]["Parts"]
    cue, = again[14]["Portfolio"]["Last"]["Ranked"]
    later, = again[15]["Portfolio"]["Last"]["Ranked"]
    require(cue["Cue"] == "Need" and cue["Dormant"] and cue["Recalled"] and
            cue["Strength"] == 3 and cue["Pressure"] == 97 and
            again[14]["Portfolio"]["Last"]["Reminded"] == [key(cue)] and
            decision(again[14])["Latest"]["Stage"] == "Continued" and
            key(cue) == key(later) and later["Dormant"] and not later["Recalled"] and
            later["Strength"] == 28 and later["Work"]["Reminders"] == 1 and
            later["Work"]["Saved"] == cue["Work"]["Saved"], "retrieval became action or permanent memory")


def rebuild(name, record, tmp):
    args, segments = OFFLINE[name]
    for n in range(segments):
        output = tmp / f"{name}-{n}.json"
        execute(*args, "--rounds", 12, "--record", output)
        data = load(output)
        require(data["Parts"] == record["Parts"][:12 * (n + 1)], (name, "prefix drift"))
        args = ("--resume", output)
    require(data == record, "offline rebuild diverged")
    if segments < 2:
        return
    # 同一份历史改用不同切点续接，不能因为新会话改变衰减或计划。只比较一次完整轮限内的段。
    first, second = (tmp / f"{name}-split-{n}.json" for n in (1, 2))
    execute(*OFFLINE[name][0], "--rounds", 5, "--record", first)
    execute("--resume", first, "--rounds", 7, "--record", second)
    require(load(second) == load(tmp / f"{name}-0.json"), "segment changed outcomes")


def variants(records, tmp):
    # 角色只看本人故事。替换所有项目的自然语言表述并调换提供者输入顺序，逐字段比较初始十二轮。
    source = load(config("personal-projects"))
    mapping = dict(zip(("清点夜间记录", "排练二重奏"), (x["Phrase"] for x in source)))
    renamed = [dict(item, Phrase=label) for item, label in zip(source, mapping)]
    items, result = tmp / "other.json", tmp / "other-first.json"
    items.write_text(json.dumps(renamed[::-1], ensure_ascii=False), encoding="utf-8")
    args = [items if x == config("personal-projects") else x for x in personal("interests")]
    execute(*args, "--rounds", 12, "--record", result)
    rendered = json.dumps(load(result)["Parts"], ensure_ascii=False)
    for label, original in mapping.items():
        require(label in rendered, "renamed offer missing")
        rendered = rendered.replace(label, original)
    require(json.loads(rendered) == records["competition"]["Parts"][:12], "unexpected dependence on project wording")

    # 真实构造达到总轮数上限的历史。检验没有 profile 时能否按新主题装配、分段重建以及拒绝第 49 轮。
    cases = [(9, 0, 89), (18, 51, 99), (11, 115, 96), (14, 240, 98), (21, 359, 93)]
    five = [dict(Id=f"p-{i}", Phrase=f"处理第{i}份校样", Minutes=m, AfterSeconds=t, Salience=s)
            for i, (m, t, s) in enumerate(cases, 1)]
    items.write_text(json.dumps(five, ensure_ascii=False), encoding="utf-8")
    args = ["--portfolio", "--start", 0, 0, 360, "--minutes", 180, "--projects", items]
    prior = []
    for segment in range(1, 5):
        result = tmp / f"ceiling-{segment}.json"
        execute(*args, "--rounds", 12, "--record", result)
        record = load(result)
        require(record["Parts"][:len(prior)] == prior and record["Projects"] == five and
                len(record["Parts"]) == 12 * segment, "prefix or project changed")
        prior = record["Parts"]
        args = ["--resume", result]
    require(verify(record)["turns"] == 48 and prior[-1]["Run"]["Stop"] == "TurnLimit" and
            "重演一致" in execute("--replay", result), "missing full-length replay")
    sink = tmp / "forty-nine.json"
    execute(*args, "--rounds", 1, "--record", sink, error="累计最多四十八轮")
    require(not sink.exists(), "published 49th turn")


def reject(records, tmp):
    path, sink = tmp / "bad.json", tmp / "not-written.json"

    def write(doc):
        path.write_text(json.dumps(doc, ensure_ascii=False), encoding="utf-8")

    # 同一条真机记录的模型请求保持原样，篡改调度和实际回执均须被空应用重算发现。
    for alter in ("strength", "rank", "order", "reminder", "progress", "attribution", "protocol", "size"):
        data = deepcopy(records["live-pair"])
        f = data["Parts"][6]["Portfolio"]["Last"]
        error = "与记录不同"
        if alter == "strength":
            f["Ranked"][0]["Strength"] -= 1
        elif alter == "rank":
            f["Ranked"].reverse()
        elif alter == "order":
            f["Order"].reverse()
        elif alter == "reminder":
            f["Reminded"].append(f["Visible"][0])
        elif alter == "progress":
            data["Parts"][-1]["Projects"]["Finished"][0]["Effort"] += SECOND
        elif alter == "attribution":
            data["Parts"][-1]["Valuation"]["Received"]["FromTurn"] += 1
        else:
            data["Protocol" if alter == "protocol" else "Rounds"] = 6 if alter == "protocol" else 49
            error = "协议、来源或分段无效"
        write(data)
        execute("--replay", path, error=error)
    data = deepcopy(records["competition"])
    data["Parts"] = data["Parts"][:37]
    data["Rounds"] = 37
    write(data)
    execute("--resume", path, "--rounds", 12, "--record", sink, error="累计最多四十八轮")
    data = deepcopy(records["fleeting"])
    data["Parts"][-1]["Portfolio"]["Last"]["Ranked"] = []
    write(data)
    execute("--resume", path, "--rounds", 2, "--record", sink, error="与记录不同")
    for field, value in (("RecallWidth", 4), ("Capacity", 5), ("RetentionMinutes", 0), ("RecallThreshold", 91)):
        profile = load(config("interests"))
        profile["Engagement"]["Resumption"]["Portfolio"][field] = value
        write(profile)
        execute("--profile", path, "--projects", config("personal-projects"), "--record", sink, error="参数无效")
    x, y = load(config("personal-projects"))
    for invalid in ([], [x, x], [x, dict(y, Phrase=x["Phrase"])], [dict(x, Minutes=0)],
                    [dict(y, AfterSeconds=-1)], [dict(x, Salience=101)], [None]):
        write(invalid)
        execute("--projects", path, "--record", sink, error="个人项目表参数无效")
    execute("--resumable", "--projects", config("personal-projects"), "--record", sink, error="仅用于第七版")
    require(not sink.exists(), "invalid input published a record")


def main():
    records, stats = {}, {}
    meters = []
    with TemporaryDirectory() as folder:
        tmp = Path(folder)
        for name in (*OFFLINE, *LIVE):
            path = BASE / f"{name}.json"
            record = records[name] = load(path)
            stats[name] = verify(record)
            meters.append(verify_usage(record))
            if name in LIVE:
                profile, items, dry, awake, delivery, length = LIVE[name]
                require(record["Profile"] == load(config(profile)) and record["Projects"] == load(config(items)) and
                        record["Initial"] == dict(DryMinutes=dry, AwakeMinutes=awake, DeliveryTicks=delivery * SECOND)
                        and len(record["Parts"]) == record["Rounds"] == length and record["Source"] == "DeepSeek" and
                        (items == "personal-projects" or record["Jobs"] == load(LONG)), "wrong live conditions")
            else:
                require(record["Source"] == "Offline", "network in control")
            report = execute("--replay", path)
            require("重演一致" in report, "replay not verified")
            if name == "live-recalled":
                require("需要唤回" in report and "未想起" in report and "段末保留" in report,
                        "recalled and retained moments missing from diagnostics")
            if name in OFFLINE:
                rebuild(name, record, tmp)
            print(name, dict(stats[name]))
        compare(records, stats)
        variants(records, tmp)
        reject(records, tmp)
    a = list(map(sum, zip(*meters)))
    require(a == [248, 1029666, 9895, 817664, 212002], "live meter mismatch")
    # 失败轮不混入可重演的完整调用。只保留汇总，按服务端已报告部分另算总量。
    for source, reason, calls in (("invalid-meaning", "InvalidMeaning", 6), ("replay-limit", "Limited", 0)):
        text = (BASE / f"{source}.txt").read_text(encoding="utf-8")
        rows = re.findall(r"输入 (\d+)，输出 (\d+)，缓存命中 (\d+)，未命中 (\d+).*?有明细 (\d+)/(\d+) 次", text)
        require(len(rows) == 2 and f"Incomplete {reason}" in text and sum(int(x[5]) for x in rows) == calls,
                "incomplete run details")
        for row in rows:
            prompt, completion, hit, miss, reported, total = map(int, row)
            require(hit + miss == prompt and reported == total, "bad incomplete meter")
            a = [x + y for x, y in zip(a, [total, prompt, completion, hit, miss])]
    require(a == [254, 1034316, 10085, 820480, 213836], "incorrect total including incomplete runs")
    print("All observed calls=%d prompt=%d completion=%d hit=%d miss=%d" % tuple(a))
    print("PASS 11 archive replays, 6 offline rebuilds, 3 split comparisons, renaming, a 48-turn replay, "
          "a rejected 49th turn, 10 forged/invalid archives "
          "and 12 invalid configurations rejected. No online requests.")


if __name__ == "__main__":
    main()
