"""第十四阶段。以真实机会、本人行动和原始结算重建选择与价值整合，回放不需要网络或密钥。"""
from collections import Counter, defaultdict
from copy import deepcopy
from itertools import combinations, groupby
import json
import re
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_life_loop import DATA, execute, load, require, ticks
from verify_motivation import verify_usage
from verify_reflection import DAY, SECOND, decision, divide
from verify_identity import axes, benefit, verify as verify_identity

BASE = DATA / "values"
HOUR = 3600 * SECOND


def sign(n):
    return int(n > 0) - int(n < 0)


def bound(n, limit):
    return max(-limit, min(limit, n))


def pair(trade):
    return tuple(sorted((trade["Chosen"]["Need"], trade["Foregone"]["Need"])))


def period(rows, left):
    """直接对整期取集合。归还关系必须来自原决策中已经存在的牵挂。"""
    good = [e for e in rows if (e["Change"] or 0) > 0]
    paid = [e for e in good if e["ReturnedFor"]]
    sample = (paid or good or rows)[-1]
    sides = {e["Trade"]["Chosen"]["Need"] for e in good or rows}
    label = "Left" if left in sides else "Right"
    if not good:
        label = "Setback" if len(sides) > 1 else label + "Setback"
        # 若两个方向都碰壁，代表尝试按确定的需要顺序取一条。
        sample = next((e for e in reversed(rows) if e["Trade"]["Chosen"]["Need"] == left), sample)
    elif len(sides) > 1 or paid:
        label = "Together" if paid else "Mixed"
    return rows[0]["At"], label, sample["Trade"]["OperationKey"], sample["ReturnedFor"]


def revise(label, priority, care):
    if label == "Together":
        return priority - sign(priority), min(4, care + 1)
    if label in ("Left", "Right"):
        return bound(priority + (1 if label == "Left" else -1), 4), max(0, care - 1)
    if label.endswith("Setback"):
        if label == "Setback" or (label == "LeftSetback" and priority > 0) or (label == "RightSetback" and priority < 0):
            priority -= sign(priority)
        return priority, max(0, care - 1)
    return priority, care


def project(profile, evidence, names, now):
    """每次从头计算。既不接收上一帧的原则，也不接收任何近期计数。"""
    duration = profile["Identity"]["MemoryDays"] * DAY
    minimum = profile["Identity"]["AgreementDays"]
    grouped = defaultdict(list)
    for item in evidence:
        if item["Basis"] != "Unverified":
            grouped[pair(item["Trade"])].append(item)
    result = []
    for (left, right), stream in sorted(grouped.items()):
        pending = None
        intervals = []
        for item in stream:
            at, tr = item["At"], item["Trade"]
            require(at <= now, "future settlement")
            if pending and pending["Until"] <= at:
                pending = None
            credited = None
            if (item["Change"] or 0) > 0:
                if pending and tr["Claim"] == pending["OperationKey"] and pending["Need"] == tr["Chosen"]["Need"]:
                    credited, pending = pending["OperationKey"], None
                elif not pending or pending["Need"] != tr["Foregone"]["Need"]:
                    pending = dict(Need=tr["Foregone"]["Need"], Since=at,
                                   Until=at + profile["Formation"]["ReturnHours"] * HOUR,
                                   OperationKey=tr["OperationKey"])
            require(credited == item["ReturnedFor"], "reused or fabricated return")
            if not intervals or at - intervals[-1][0]["At"] >= DAY:
                intervals.append([])
            intervals[-1].append(item)
        periods = [period(group, left) for group in intervals]
        done = [row for row in periods if row[0] <= now - DAY]
        priority = care = 0
        changed = []
        meaning = 0
        for index in range(minimum, len(done) + 1):
            tail = done[index - minimum:index]
            since = tail[0][0]
            last, label, example, returned = tail[-1]
            closed = last + DAY
            if closed - since > duration or len({x[1] for x in tail}) != 1:
                continue
            p, c = revise(label, priority, care)
            if (p, c) == (priority, care):
                continue
            changed.append(dict(Since=since, At=closed, OldPriority=priority, OldCare=care, Priority=p,
                                Care=c, First=tail[0][2], Last=example, ReturnedFor=returned))
            if (2 if c else sign(p)) != (2 if care else sign(priority)):
                meaning = closed
            priority, care = p, c
        recent = [row for row in periods if row[0] > now - duration][-8:]
        if not recent and not changed:
            continue
        current = recent[-1][1] if recent else ""
        closed = [row[1] for row in recent if row[0] <= now - DAY]
        count = 0
        if closed and closed[-1] != "Mixed":
            count = len(list(next(groupby(reversed(closed)))[1]))
        if pending and pending["Until"] <= now:
            pending = None
        waiting = care and pending and len(periods) > len(done) and current in ("Left", "Right")
        p, c = revise(current, priority, care)
        doubt = bool(changed and not waiting and (abs(p) < abs(priority) or c < care))
        first = changed[0] if changed else None
        title, asked = next(((s, t) for k, t, s in reversed(names) if first and k == first["Last"] and
                             meaning <= t <= now), (None, None))
        result.append(dict(Left=left, Right=right, Origin=first, Revision=changed[-1] if changed else None,
                           Priority=priority, Care=care, Periods=len(recent), Pattern=current, Agreement=count,
                           Reconsidering=doubt, Pending=pending, Title=title, Asked=asked))
    return result


def compare_options(profile, frame, identity, part, watching):
    """对照本人的原始需要和对应线路。途中不从未来结算倒推手段。"""
    event = decision(part)
    reply = event["Decision"]
    for field in ("Turn", "At", "Guarded", "Watching"):
        require(frame[field] == identity[field], ("misaligned", field))
    require(frame["Voice"] in reply["Experience"], "no delivery to the role")
    for field in ("PrincipleChange", "OperationKey", "ValueTrade", "Proposed", "ReturnedFor", "Reconsidering"):
        require(field not in reply["Experience"] and field not in json.dumps(reply["Interpretation"]), "private fields")
    choices = frame["Options"]
    threshold = profile["Formation"]["MinimumPressure"]
    require(len({o["Phrase"] for o in choices}) == len(choices), "ambiguous options")
    if frame["Guarded"]:
        require(not choices, "protected state used a trade")
    for o in choices:
        require(threshold <= o["Pressure"] <= 100, "weak comparison")
    if frame["Watching"]:
        watch = watching[frame["Turn"]]
        require(watch["At"] == frame["At"] and watch["Turn"] == frame["Turn"], "wrong watch")
        return next((o["Need"] for o in choices if o["Phrase"] == watch["Current"]["Phrase"]), None)
    require(frame["Voice"] in part["Purpose"]["Voice"], "planning did not receive principle")
    moment = part["Moment"]
    attending = {(s["Source"], s["Topic"]) for s in moment["Selected"]}
    for o in choices:
        key = o["Need"]
        spec, = [n for n in profile["Needs"] if n["Key"] == key]
        need, = [n for n in moment["Needs"] if n["Key"] == key]
        pressure = max(need["Felt"], need["Internal"]) * spec["Importance"] // 100
        weights = [l["Relevance"] for l in profile["Links"] if l["Need"] == key and l["Option"] and
                   (l["Source"], l["Topic"]) in attending]
        require(o["Phrase"] in reply["Experience"] and pressure == need["Strength"] and
                any(pressure * w // 100 == o["Pressure"] for w in weights), "ungrounded pressure")
    covered = {n for v in axes(profile) for n in v["Needs"]}
    require([v for v in choices if v["Need"] in covered] ==
            [{k: o[k] for k in ("Phrase", "Need", "Pressure")} for o in identity["Options"]
             if o["Pressure"] >= threshold], "lost an eligible method")
    return None


def conflicts(frame, profile, identity, rules, doing):
    """独立求需要组合，抵扣原有经验的同向对称部分，再把冲突合并到每个现实需要。"""
    applied = {v["Value"]: (v["Applied"], v["Anchor"]) for v in identity["Positions"]}
    stances = {n: applied[v["Key"]] for v in axes(profile) for n in v["Needs"]}
    strongest = defaultdict(int)
    for item in frame["Options"]:
        key = item["Need"]
        strongest[key] = max(strongest[key], item["Pressure"])
    pulls = defaultdict(list)
    groups = []
    for a, b in combinations(sorted(strongest), 2):
        x, y = strongest[a], strongest[b]
        if abs(x - y) > 25 or frame["Watching"] and doing not in (a, b):
            continue
        rule = next((r for r in rules if (r["Left"], r["Right"]) == (a, b)), None)
        origin = rule and rule["Origin"] and rule["Origin"]["Last"]
        reason, q = "Open", 0
        if origin and (rule["Priority"] or rule["Care"]):
            reason, q = "Priority", 3 * rule["Priority"]
            care = rule["Care"]
            if care and rule["Pending"]:
                reason = "Return"
                q += (5 if rule["Pending"]["Need"] == a else -5) * care
            elif care:
                reason = "Balance"
                q += divide((x - y) * care, 8)
            if rule["Reconsidering"]:
                reason, q = "Reconsider", divide(q, 2)
        proposed = divide(bound(q, 12) * profile["Formation"]["Influence"], 100)
        sa, aa = stances.get(a, (0, 0))
        sb, ab = stances.get(b, (0, 0))
        # 仅两方的已学习分量都在支持本次方向时，才有交集。
        shared = 0
        if (sa - aa) * proposed > 0 and (sb - ab) * proposed < 0:
            shared = sign(proposed) * min(abs(sa - aa), abs(sb - ab), abs(proposed))
        delta = proposed - shared
        groups.append(dict(Left=a, Right=b, LeftPressure=x, RightPressure=y, Principle=origin,
                           Reason=reason, Prior=sa - sb, Proposed=proposed, Overlap=shared, Shift=delta))
        if reason != "Open":
            pulls[a].append((proposed, delta, sa - sb))
            pulls[b].append((-proposed, -delta, sb - sa))
    effects = []
    for key, rows in sorted(pulls.items()):
        before = stances.get(key, (0, 0))[0]
        after = bound(before + divide(sum(row[1] for row in rows), len(rows)), 24)
        others = {sign(row[0]) for row in rows}
        split = {-1, 1} <= others or any(q * prior < 0 for q, _, prior in rows)
        effects.append(dict(Need=key, Count=len(rows), Points=after - before, Divided=split))
    require(frame["Conflicts"] == groups and frame["Adjustments"] == effects, (frame["Turn"], "wrong arbitration"))
    return groups


def chosen_phrase(reply):
    if not reply["Interpretation"]:
        return reply["Intention"].split("「")[0]
    request = reply["Interpretation"]
    meaning = request["Meaning"]
    pick = meaning["Sequence"]["First"] if meaning["Sequence"] else meaning["Pick"]
    require(pick > 0 and (meaning["Sequence"] or meaning["Kind"] == "now"), "no initial choice")
    return request["Input"]["Options"][pick - 1]["Phrase"]


def bind(parts, launched, key):
    turn = launched - int(decision(parts[launched - 1])["Decision"]["Verifying"])
    initial = parts[turn - 1]
    frame = initial["Values"]["Last"]
    if frame["Guarded"] or parts[launched - 1]["Values"]["Last"]["Guarded"]:
        return None
    phrase = chosen_phrase(decision(initial)["Decision"])
    chosen = next((o for o in frame["Options"] if o["Phrase"] == phrase), None)
    if not chosen:
        return None
    strongest = {}
    for o in sorted(frame["Options"], key=lambda r: (-r["Pressure"], r["Phrase"])):
        strongest.setdefault(o["Need"], o)
    own = chosen["Need"]
    alternatives = [o for other, o in strongest.items() if other != own and
                    max(abs(chosen["Pressure"] - o["Pressure"]),
                        abs(strongest[own]["Pressure"] - o["Pressure"])) <= 25]
    if not alternatives or sum(o["Pressure"] == alternatives[0]["Pressure"] for o in alternatives) > 1:
        return None
    rival = alternatives[0]
    pair_key = sorted([own, rival["Need"]])
    claim = next((p["Pending"]["OperationKey"] for p in frame["Principles"]
                  if [p["Left"], p["Right"]] == pair_key and p["Pending"] and p["Pending"]["Need"] == own), None)
    return dict(Turn=turn, At=ticks(decision(initial)["At"]), FromTurn=launched, OperationKey=key,
                Chosen=chosen, Foregone=rival, Claim=claim)


def name(part, profile, groups, rules, stats):
    frame = part["Values"]["Last"]
    invitation = frame["Naming"]
    reply = decision(part)["Decision"]
    offered = frame["Voice"]
    if not profile["Formation"]["Influence"] or frame["Guarded"] or not groups or reply["Verifying"]:
        require(not offered and invitation is None, "told to follow an unavailable principle")
    if invitation is not None:
        require(len(groups) == 1 and not frame["Watching"] and groups[0]["Principle"] == invitation,
                "ambiguous invitation")
        rule, = [p for p in rules if p["Origin"] and p["Origin"]["Last"] == invitation]
        require(offered and (rule["Care"] or rule["Priority"]) and not rule["Title"] and
                not rule["Reconsidering"] and (rule["Asked"] is None or frame["At"] - rule["Asked"] >= DAY),
                "premature, stale or duplicated invitation")
        require(all(s["Wish"] in offered for s in profile["Needs"] if s["Key"] in (rule["Left"], rule["Right"])),
                "missing side of the decision")
    label = None
    if part["Agent"]:
        notes = [json.loads(call["Arguments"]) for exchange in part["Agent"]["Calls"] if exchange["Channel"] == "role"
                 for call in exchange["Tools"] if call["Name"] == "arrange"]
        fields = {"memo", "edit", "goal", "steps"}
        if invitation is not None:
            fields.add("title")
            require(notes, "missing the original naming opportunity")
        if notes:
            require(set(notes[-1]) == fields, "note did not use the current permissions")
            label = notes[-1].get("title") or None
            if label:
                require(2 <= len(label) <= 18 and label == label.strip() and "  " not in label and
                        all(c == " " or c.isalpha() for c in label), "invalid name")
            if "title" in notes[0] and invitation is None:
                require(len(notes) == 2 and notes[0]["title"] == "" and "title" not in notes[1],
                        "unapproved label accepted")
                stats["corrected"] += 1
    if invitation is not None:
        stats["named"] += label is not None
        return invitation, frame["At"], label
    return None


def verify(record):
    verify_identity(record, protocol=10)
    profile, parts = record["Profile"], record["Parts"]
    watches = {w["Turn"]: w for p in parts for e in p["Run"]["Events"] if (w := e.get("Watch"))}
    duration = profile["Identity"]["MemoryDays"] * DAY
    history, evidence, names = [], [], []
    active, origins, paused = None, {}, set()
    stats = Counter()
    for turn, part in enumerate(parts, 1):
        data, end = part["Values"], ticks(part["Run"]["Now"])
        frame = data["Last"]
        require(data["At"] == end, "stale projection")
        before = project(profile, evidence, names, frame["At"])
        require(frame["Principles"] == before, (turn, "rule used the future"))
        identity = part["Identity"]["Last"]
        doing = compare_options(profile, frame, identity, part, watches)
        groups = conflicts(frame, profile, identity, before, doing)
        stats["opportunities"] += len(groups)
        stats["split"] += any(a["Divided"] for a in frame["Adjustments"])
        stats["shortened"] += part.get("Purpose", {}).get("Route") == "LeaveRoom"
        invitation = name(part, profile, groups, before, stats)
        if invitation:
            names.append(invitation)
        for event in part["Run"]["Events"]:
            last, at = event["Latest"], ticks(event["At"])
            key, stage = last["OperationKey"], last["Stage"]
            if stage in ("Running", "Accepted", "Completed") and key not in origins:
                require(key > 0 and active is None and decision(part)["Latest"]["Stage"] == "Admitted", "wrong start")
                origins[key] = bind(parts, turn, key)
                active = key
            if event.get("Decision") and stage == "Paused":
                require(key == active, "paused the wrong attempt")
                paused.add(key)
                active = None
            if event.get("Decision") and stage == "Resumed":
                require(active is None and key in paused, "duplicated launch on resume")
                paused.remove(key)
                active = key
            if stage not in ("Completed", "Stopped"):
                continue
            require(active == key, "mismatched terminal")
            active = None
            tr = origins[key]
            if stage == "Stopped" or tr is None:
                continue
            basis, delta = benefit(record, part, dict(Choice=tr["Chosen"], Turn=tr["Turn"], FromTurn=tr["FromTurn"]), at)
            prior = next((p for p in project(profile, evidence, names, at) if (p["Left"], p["Right"]) == pair(tr)), None)
            claim = prior and prior["Pending"]
            paid = tr["Claim"] if (delta or 0) > 0 and claim and claim["OperationKey"] == tr["Claim"] else None
            outcome = dict(Trade=tr, At=at, Basis=basis, Change=delta, ReturnedFor=paid)
            history.append(outcome)
            if basis != "Unverified" and (prior or (delta or 0) > 0):
                evidence.append(outcome)
            stats[basis] += 1
            stats["returns"] += paid is not None
            stats["confirmed"] += tr["Turn"] != tr["FromTurn"]
        require(data["Current"] == origins.get(active), (turn, "attribution changed"))
        require(data["Recent"] == [e for e in history if end - e["At"] < duration][-8:], (turn, "wrong history"))
        require(data["Principles"] == project(profile, evidence, names, end), (turn, "post-outcome drift"))
    require(active is None and not paused, "unsettled example")
    return stats


def parameters(name):
    return BASE / (name + ".input.json")


def setup(path):
    return ("--minutes", 115, "--start", 0, 0, 10800, "--jobs", DATA / "identity" / "studio.input.json",
            "--profile", path)


def breaks(first=4, last=27):
    return "--away", first, 27, "--away", 8, last


OFFLINE = {"default": ("--recorded", "--minutes", 60), "guarded": setup(parameters("guarded")) + breaks(3),
           "priority": setup(parameters("priority")) + breaks(3),
           "priority-zero": setup(parameters("priority-zero")) + breaks(3),
           "integration": setup(parameters("integration")) + breaks(),
           "integration-zero": setup(parameters("integration-zero")) + breaks(),
           "silence": setup(parameters("integration")) + breaks(last=216)}
LIVE = {"live-integration": 37, "live-conflict": 47, "live-emergence": 20}


def check_effects(records):
    def score(part, need):
        return next(g["Score"] for g in part["Purpose"]["Goals"] if g["Need"] == need)

    def first_rule(part):
        p, = part["Values"]["Principles"]
        return p

    for run in ("priority", "integration"):
        on, off = records[run], records[run + "-zero"]
        policy = deepcopy(on["Profile"])
        policy["Formation"]["Influence"] = 0
        require(policy == off["Profile"], "more than one setting changed")
        for a, b in zip(on["Parts"][:8], off["Parts"][:8]):
            # 旁观组不获得原则自述，行动与收益、未加权的需要及证据完全相同。
            for field in ("World", "Body", "Economy", "Moment"):
                require(a.get(field) == b.get(field), ("unmatched histories", field))
            # 两个层次共用一段自述预算。叙述可变，依据、偏置和存续时间不可变。
            expected = deepcopy(a["Identity"])
            expected["Last"]["Voice"] = b["Identity"]["Last"]["Voice"]
            require(expected == b["Identity"], "different identity evidence")
            require(a["Values"]["Recent"] == b["Values"]["Recent"] and
                    a["Values"]["Principles"] == b["Values"]["Principles"] and
                    decision(a)["Decision"]["Intention"] == decision(b)["Decision"]["Intention"], "different history")
        a, b = on["Parts"][8], off["Parts"][8]
        require(a["Moment"] == b["Moment"] and a["Values"]["Last"]["Options"] == b["Values"]["Last"]["Options"],
                "not the same situation")
        if run == "priority":
            c, = a["Values"]["Last"]["Conflicts"]
            require((c["Prior"], c["Proposed"], c["Overlap"], c["Shift"]) == (4, 3, 2, 1), "double counted")
            require(score(a, c["Left"]) == score(b, c["Left"]) + 1 and
                    score(a, c["Right"]) == score(b, c["Right"]) - 1, "wrong relative preference")
        else:
            require(len(axes(on["Profile"])) == 1 and first_rule(a)["Care"] == 1 and
                    a["Purpose"]["Route"] == "LeaveRoom" and b["Purpose"]["Route"] == "Repeat" and
                    a["Purpose"]["Steps"] == b["Purpose"]["Steps"][:1] and len(b["Purpose"]["Steps"]) == 4,
                    "integration did not alter the automatic commitment")
    quiet = records["silence"]["Parts"][8]["Values"]
    require(not quiet["Recent"] and quiet["Principles"][0]["Periods"] == 0 and
            quiet["Principles"][0]["Origin"] == first_rule(records["integration"]["Parts"][8])["Origin"],
            "absence erased or exaggerated the rule")
    guard = records["guarded"]["Parts"][8]["Values"]["Last"]
    require(guard["Guarded"] and not guard["Voice"] and not guard["Conflicts"] and guard["Principles"][0]["Origin"],
            "a long-term rule overrode protection")

    for name in LIVE:
        r = records[name]
        require(r["Profile"] == load(parameters(name.removeprefix("live-"))), (name, "unexpected profile"))
        require(r["Jobs"] == load(DATA / "identity" / "studio.input.json"), "unexpected job input")
    p = records["live-integration"]["Parts"]
    old, new = first_rule(p[24]), first_rule(p[32])
    require(old["Title"] and old["Origin"] == new["Origin"] and new["Title"] == old["Title"] and
            not new["Periods"] and not p[32]["Values"]["Recent"] and new["Care"] == 2 and
            new["Revision"]["At"] == p[25]["Values"]["Recent"][-1]["At"] + DAY and
            new["Title"] in p[32]["Values"]["Last"]["Voice"], "continuity across long absence")
    require([p[i]["Values"]["Last"]["Conflicts"][0]["Shift"] for i in (26, 30)] == [-5, 5] and
            [p[i]["Values"]["Recent"][-1]["ReturnedFor"] for i in (27, 31)] == [11, 13], "both directions")

    p = records["live-conflict"]["Parts"]
    narrow = p[23]["Values"]["Last"]
    require(sorted(o["Pressure"] for o in narrow["Options"]) == [52, 79] and not narrow["Conflicts"] and
            p[24]["Economy"]["Balance"] - p[23]["Economy"]["Balance"] == 650 and
            p[24]["Values"]["Recent"] == p[23]["Values"]["Recent"] and
            p[26]["Values"]["Recent"][-1]["ReturnedFor"] == 9, "paid but not a comparable choice")
    require(all(decision(p[i])["Decision"]["Verifying"] for i in (34, 35)) and
            not decision(p[36])["Decision"]["Verifying"] and
            "两次都没能确认" in decision(p[36])["Decision"]["Experience"], "no return to deliberation")
    seen = [{s["Source"] for s in p[i]["Moment"]["Selected"]} for i in (35, 36)]
    require("transit" not in seen[0] and "transit" in seen[1] and
            p[37]["World"]["Here"] != p[36]["World"]["Here"] and p[40]["Body"]["Dry"] < p[39]["Body"]["Dry"],
            "no actual alternative or change")
    c, = p[33]["Values"]["Last"]["Conflicts"]
    require((c["Prior"], c["Shift"]) == (12, -5) and all(a["Divided"] for a in p[33]["Values"]["Last"]["Adjustments"])
            and first_rule(p[33])["Pending"]["OperationKey"] == 13 and
            all(first_rule(item)["Pending"]["OperationKey"] == 13 for item in p[34:42]) and
            p[42]["Values"]["Recent"][-1]["ReturnedFor"] == 13, "lost the unresolved side")
    require(all(p[i]["Purpose"]["Route"] == "Personal" for i in (30, 31, 32)), "overrode personal plan")

    r = records["live-emergence"]
    p = r["Parts"]
    learned = first_rule(p[-1])
    unowned = {learned["Left"], learned["Right"]} - {n for v in axes(r["Profile"]) for n in v["Needs"]}
    require(len(unowned) == 2 and learned["Priority"] == -1 and learned["Title"] and
            all(not part["Identity"]["Recent"] for part in p), "not a new principle")
    require(len(p[14]["Values"]["Last"]["Conflicts"]) > 1 and first_rule(p[14])["Asked"] is None and
            p[16]["Values"]["Last"]["Naming"] == learned["Origin"]["Last"] and
            not first_rule(p[16])["Care"], "name was assigned to the wrong choice")
    require(not p[16]["Values"]["Last"]["Principles"][0]["Title"] and
            learned["Title"] in p[18]["Values"]["Last"]["Voice"], "name bypassed consumption")


def totals(records):
    meters = [verify_usage(r) for r in records.values()]
    valid = list(map(sum, zip(*meters)))
    require(valid == [223, 882279, 9242, 749952, 132327], "accepted usage mismatch")
    old = load(BASE / "superseded.json")
    require([(x["For"], x["After"], len(x["Parts"]), x["Reason"]) for x in old] ==
            [("live-integration", 22, 14, "Ambiguous"), ("live-conflict", 36, 3, "Repetition"),
             ("live-emergence", 14, 6, "Ambiguous"), ("live-emergence", 16, 4, "Scope")], "wrong branch")
    # 调试分支只计旧尾段。按原分叉点接回保留的前缀可复核业务事件，不冒充当前版本的成功重演。
    for x in old:
        meters.append(verify_usage(dict(x, Source="DeepSeek")))
        r = records[x["For"]]
        parts = x["Parts"]
        full = r["Parts"][:x["After"]] + parts
        verify_identity(dict(r, Parts=full, Rounds=len(full)), protocol=10)
        if x["Reason"] == "Repetition":
            require(all(decision(p)["Decision"]["Verifying"] and decision(p)["Latest"]["Stage"] == "Proposed"
                        for p in parts), "missing unconfirmed repetitions")
        elif x["Reason"] == "Ambiguous":
            frame = parts[0]["Values"]["Last"]
            require(frame["Naming"] and len(frame["Conflicts"]) > 1, "missing ambiguous choice")
        else:
            attempts = [json.loads(t["Arguments"]) for c in parts[2]["Agent"]["Calls"] for t in c["Tools"]
                        if t["Name"] == "arrange"]
            require(len(attempts) == 2 and attempts[0]["title"] == "" and "title" not in attempts[1],
                    "wrong correction history")
    failed = (BASE / "invalid-reply.txt").read_text(encoding="utf-8")
    require("第 17 轮" in failed and "Incomplete InvalidReply" in failed and "title=文本(0)" in failed,
            "wrong rejected attempt")
    rows = re.findall(r"输入 (\d+)，输出 (\d+)，缓存命中 (\d+)，未命中 (\d+).*?有明细 (\d+)/(\d+) 次", failed)
    require(len(rows) == 2, "incomplete usage missing")
    for prompt, output, hit, miss, count, reported in rows:
        require(count == reported and int(prompt) == int(hit) + int(miss), "invalid incomplete usage")
        meters.append(list(map(int, (count, prompt, output, hit, miss))))
    total = list(map(sum, zip(*meters)))
    require(total == [287, 1091449, 12118, 923136, 168313], "wrong total usage")
    print("accepted", valid, "including superseded and incomplete", total)


def variants(records, tmp):
    # 旁观组保留所有观察。去掉新版诊断与开关，逐字段对照新建的第九版实例。
    old = deepcopy(records["integration-zero"])
    old["Protocol"] = 9
    del old["Profile"]["Formation"]
    for p in old["Parts"]:
        del p["Values"]
    profile = tmp / "previous.input.json"
    profile.write_text(json.dumps(old["Profile"], ensure_ascii=False), encoding="utf-8")
    path = tmp / "previous.json"
    execute("--identity", *setup(profile), *breaks(), "--rounds", 12, "--record", path)
    require(load(path) == old, "observation only changed earlier behavior")
    prefix, out = tmp / "prefix.json", tmp / "resumed.json"
    execute(*setup(parameters("integration")), "--rounds", 4, "--record", prefix)
    execute("--resume", prefix, *breaks(), "--rounds", 8, "--record", out)
    require(load(out) == records["integration"], "changed evidence after restart")
    print("matched protocol 9, zero influence and a 4 + 8 split with absences")


def reject(records, tmp):
    path, sink = tmp / "changed.json", tmp / "forbidden.json"

    def write(obj):
        path.write_text(json.dumps(obj, ensure_ascii=False), encoding="utf-8")

    invalid = "协议、来源或分段无效"
    mismatch = "与记录不同"

    # 只改一处。包括已分离的决定快照、立即归因、形成时刻、冲突抵扣、命名与可验证的真实结算。
    checks = [
        ("integration", 1, "Current.OperationKey", -1),
        ("integration", 3, "Recent.0.Trade.Foregone.Pressure", 0),
        ("integration", 4, "Recent.-1.ReturnedFor", None),
        ("integration", 4, "Last.Principles.0.Pending.Until", 1),
        ("integration", 9, "Last.Options.0.Pressure", 0),
        ("integration", 9, "Last.Principles.0.Origin.Last", 0),
        ("integration", 9, "Principles.0.Care", 4),
        ("integration", 10, "Last.Naming", None),
        ("priority", 9, "Last.Conflicts.0.Overlap", 0),
        ("priority", 9, "Last.Adjustments.0.Points", 0),
        ("live-integration", 25, "Principles.0.Title", "改过的名字"),
        ("live-conflict", 43, "Recent.-1.Change", 1)
    ]
    for name, turn, pattern, replacement in checks:
        r = deepcopy(records[name])
        at = r["Parts"][turn - 1]["Values"]
        *parents, field = pattern.split(".")
        for step in parents:
            at = at[int(step) if isinstance(at, list) else step]
        require(at[field] != replacement, ("test must actually mutate", pattern))
        at[field] = replacement
        write(r)
        execute("--replay", path, error=mismatch)
        if pattern == "Last.Principles.0.Origin.Last":
            execute("--resume", path, "--rounds", 1, "--record", sink, error=mismatch)
    # 只换原工具里名字的值，保留其他字节。即使新名字本身合法，也不是该段对话的原件。
    r = deepcopy(records["live-integration"])
    tool = r["Parts"][24]["Agent"]["Calls"][0]["Tools"][0]
    original = json.loads(tool["Arguments"])["title"]
    require(tool["Name"] == "arrange" and tool["Arguments"].count(original) == 1, "missing name in tool")
    tool["Arguments"] = tool["Arguments"].replace(original, "另一种说法")
    write(r)
    execute("--replay", path, error="Incomplete InvalidReply")
    for where in ("frame", "policy", "version"):
        r = deepcopy(records["integration"])
        if where == "frame":
            del r["Parts"][-1]["Values"]
        elif where == "policy":
            del r["Profile"]["Formation"]
        else:
            r["Protocol"] = 9
        write(r)
        execute("--replay", path, error=invalid)
    raw = json.dumps(records["integration"], ensure_ascii=False)
    path.write_text('{"Protocol": 10,' + raw[1:], encoding="utf-8")
    execute("--replay", path, error="包含重复字段")
    execute("--resume", tmp / "prefix.json", "--away", 3, 27, "--rounds", 1, "--record", sink, error="只能追加")
    execute("--identity", *setup(parameters("integration")), "--record", sink, error="只接受第九版")
    profile = load(parameters("priority"))
    del profile["Identity"]
    write(profile)
    execute(*setup(path), "--record", sink, error="需要自我认识配置")
    limits = (("Influence", -1), ("Influence", 101), ("ReturnHours", 0), ("ReturnHours", 25),
              ("MinimumPressure", 19), ("MinimumPressure", 81))
    for field, value in limits:
        profile = load(parameters("integration"))
        profile["Formation"][field] = value
        write(profile)
        execute(*setup(path), "--record", sink, error="参数无效")
    require(not sink.exists(), "rejected operation created an archive")
    print(len(checks), "field mutations, a changed tool response, invalid profiles, protocol changes and forged resume rejected")


def main():
    records = {}
    with TemporaryDirectory() as folder:
        tmp = Path(folder)
        for name in (*OFFLINE, *LIVE):
            path = BASE / f"{name}.json"
            record = records[name] = load(path)
            stats = verify(record)
            require(record["Rounds"] == len(record["Parts"]) == LIVE.get(name, 12) and
                    record["Parts"][-1]["Run"]["Stop"] == "TurnLimit", "wrong observation budget")
            require(record["Source"] == ("DeepSeek" if name in LIVE else "Offline"), "wrong model source")
            report = execute("--replay", path)
            require("重演一致" in report and "选择前权衡" in report, "record did not replay")
            if name in OFFLINE:
                output = tmp / f"{name}.json"
                execute(*OFFLINE[name], "--rounds", 12, "--record", output)
                require(load(output) == record, (name, "offline rebuild diverged"))
            print(name, dict(stats))
        check_effects(records)
        totals(records)
        variants(records, tmp)
        reject(records, tmp)
    print("Formation, conflict and integration verified without network access.")


if __name__ == "__main__":
    main()
