"""从空实例重演外部档案，独立按工资流水、当时可见的机会和个人反馈复算价值。无网络依赖。"""
from copy import deepcopy
import csv
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_life_loop import DATA, execute, load, require, ticks, verify_parts
from verify_motivation import verify_mental, verify_usage
from verify_purpose import DAY, MINUTE, toward_zero, verify_feedback, visible

BASE = DATA / "value"
LIMIT = (1 << 63) - 1
OFFLINE = ("", "-small", "-half", "-full", "-away", "-forecast", "-dual", "-review")
ONLINE = ("", "-offer-a", "-offer-b", "-forecast", "-dual", "-review")


def estimate(old, terms, now, lifetime):
    amount, effort = terms
    if not old or old["terms"] != terms or now - old["at"] >= lifetime:
        return amount, effort, 0, 0
    age = now - old["at"]
    require(age >= 0, "future experience")
    delta = old["gain"] + toward_zero((amount - old["gain"]) * age, lifetime)
    risk = old["variance"] - old["variance"] * age // lifetime
    # 此处只验收给定的定时工作，实际有效投入等于报价时长。暂停和未知投入另由单元测试覆盖。
    return delta, effort, risk, old["samples"]


def offers(part, jobs, levels, balance, earned, rule, lifetime):
    view, purpose = part["Valuation"], part["Purpose"]
    now = view["At"]
    options = visible(part)
    choices = [c for c in view["Choices"] if c["Need"] == rule["Need"]]
    by_name = {c["Phrase"]: c for c in choices}
    require(len(by_name) == len(choices), "duplicate value")
    seen, quoted = set(), {}
    for job in jobs:
        phrase = "做一份" + job["Title"]
        if phrase not in options:
            continue
        seen.add(phrase)
        level = levels[job["Skill"]]
        require(level >= job["Minimum"] and balance + job["PayFen"] <= 10000, "unavailable job")
        minutes = max(1, job["WorkMinutes"] - (level - job["Minimum"]))
        terms = (job.get("EstimatedPayFen", job["PayFen"]), minutes * MINUTE)
        key = job["Id"]
        delta, effort, spread, count = estimate(earned.get(key), terms, now, lifetime)
        conf = next((x["Confidence"] for x in purpose["Experience"]
                     if x["Source"] == "commerce" and x["Option"] == "work" and x["Target"] == "w_" + key), 50)
        short = max(0, rule["Target"] - balance)
        gain = min(short, delta) * 100 // rule["Target"]
        cost = rule["TimeWeight"] * minutes // (minutes + 30)
        net = gain * conf // 100 - cost - spread // 2
        require(by_name.get(phrase) == {
            "Need": rule["Need"], "Phrase": phrase, "Delta": delta, "EffortTicks": effort,
            "Samples": count, "Confidence": conf, "Benefit": gain, "Cost": cost,
            "Risk": spread // 2, "Net": net, "Repetitions": (short + delta - 1) // delta
        }, (now, phrase, "wrong assessment"))
        quoted[key] = (terms, delta, spread, count)
    require(seen == by_name.keys(), "valued invisible work")
    if (purpose["Focus"] == rule["Need"] and purpose["Route"] in ("Direct", "Repeat")
            and purpose["Steps"] and purpose["Steps"][0] in seen):
        chosen = by_name[purpose["Steps"][0]]
        require(purpose["Steps"] == [chosen["Phrase"]] * min(6, chosen["Repetitions"]),
                "unbounded plan or wrong repetitions")
    return quoted


def verify_rest(data):
    """按样例的初始清醒时间和真实短休核对疲惫。每次实际休息前核对未跨过强制入睡边界。"""
    start = ticks(data["Start"])
    rested, receipt, last = 0, None, None
    attempts, expected, risk, first_zero = 0, -1, 0, None
    review = data["Profile"]["Planning"]["ReviewMinutes"] * MINUTE
    for part in data["Parts"]:
        run, view = part["Run"], part["Valuation"]
        elapsed = view["At"] - start
        awake = 30 * MINUTE + elapsed - rested
        tired = int(awake >= 120 * MINUTE)
        require(0 <= awake < 240 * MINUTE, "wrong awake interval")
        reading, = (r for r in view["Readings"] if r["Need"] == "energy")
        require(reading["Value"] == reading["Remaining"] == tired and
                reading["State"] == ("Short" if tired else "Met"), "wrong body reading")
        transition = "Confirmed" if last is None else "Reopened" if tired > last else "Reached" if tired < last else ""
        require(reading["Transition"] == transition, "wrong body transition")
        last = tired
        report = view["Received"]
        if receipt:
            delta = tired - 1
            surprise = (expected - delta) * 100
            require(report and report["Need"] == "energy" and report["FromTurn"] == receipt
                    and report["Version"] == reading["Version"] and report["Delta"] == report["LearnedDelta"] == delta
                    and report["Expected"] == expected and report["Surprise"] == surprise
                    and report["Relief"] == -70 * delta and report["EffortTicks"] == 10 * MINUTE, "rest receipt")
            met = any(g["Need"] == "energy" and g["Status"] == "Achieved" for g in part["Purpose"]["Goals"])
            require(met == (not tired), "rest completion was mistaken for recovery")
            if not delta:
                first_zero = view["At"]
            attempts += 1
            expected = delta
            risk = (risk + abs(surprise)) // 2
            receipt = None
        else:
            require(not report or report["Need"] != "energy", "unearned recovery")
        actions = [c for c in view["Choices"] if c["Need"] == "energy"]
        require(bool(actions) == ("休息一会儿" in visible(part)), "imagined opportunity")
        if actions:
            action, = actions
            require(tired and (action["Samples"], action["Delta"], action["Benefit"], action["Risk"],
                               action["Net"], action["EffortTicks"]) ==
                    (attempts, expected, -100 * expected, risk // 2, -50 * expected - 6 - risk // 2, 10 * MINUTE),
                    "wrong rest valuation")
        if part["Purpose"]["Route"] == "Recheck":
            require(first_zero is not None and view["At"] >= first_zero + review and expected == 0
                    and part["Purpose"]["Steps"] == ["休息一会儿"], "premature or optimistic retry")
        end = run["Events"][-1]
        if end["Latest"]["Stage"] == "Completed" and end["Latest"]["Action"] == "rest":
            require(tired and ticks(end["At"]) - view["At"] == 10 * MINUTE, "wrong rest duration")
            rested += 90 * MINUTE
            receipt = view["Turn"]
        require(part["Body"]["AwakeTime"] == 30 * MINUTE + ticks(run["Now"]) - start - rested,
                "unexpected waking time")
    require(rested > 0 and not receipt, "missing rest or feedback")


def verify_value(data):
    """每轮先按前一轮结算推进记忆，再读本轮看见的账户，最后才处理本轮的真实结算。"""
    require(data["Protocol"] == 4, "wrong protocol")
    verify_mental(data, answered=None)
    profile = data["Profile"]
    rule, = (c for c in profile["Criteria"] if c["Metric"] == "balance_fen")
    dual = len(profile["Criteria"]) == 2
    if dual:
        verify_rest(data)
    policy = profile["Planning"]
    need = next(n for n in profile["Needs"] if n["Key"] == rule["Need"])
    require((rule["Metric"], rule["Baseline"], rule["Source"], rule["Topic"]) ==
            ("balance_fen", 0, "commerce", "desk"), "unexpected test scale")
    require(not any(l["Relief"] for l in profile["Links"] if l["Need"] == rule["Need"]), "double reward")
    lifetime = policy["MemoryDays"] * DAY
    jobs = {j["Id"]: j for j in data["Jobs"]}
    levels = {j["Skill"]: 0 for j in jobs.values()}
    target = rule["Target"]
    base, epoch, rise = need["Initial"], ticks(data["Start"]), ticks(need["Rise"])
    balance, version, known, state = 0, 1, False, None
    prior, pending, ledger, earned, habits = None, None, [], {}, {}
    payments, achieved = [], []
    for i, part in enumerate(data["Parts"], 1):
        view, purpose, moment = part["Valuation"], part["Purpose"], part["Moment"]
        events = part["Run"]["Events"]
        now = ticks(events[0]["At"])
        require((view["At"], view["Turn"]) == (purpose["At"], purpose["Turn"]) == (now, i), "stale window")
        story = events[0]["Decision"]["Experience"]
        require(purpose["Voice"] in story and not any(k in story for k in
                ("LearnedDelta", "balance_fen", "EstimatedPayFen", "OperationKey", "EffortTicks", "Confidence")),
                "wrong subjective account")
        received = view["Received"]
        require(not received or received["Need"] == rule["Need"] or dual and received["Need"] == "energy",
                "unexpected return")
        require(bool(received and received["Need"] == rule["Need"]) == bool(pending),
                "missing or unearned personal return")
        pressure = min(100, base + 100 * (now - epoch) // rise)
        effective = received["Delta"] < 0 if received and received["Need"] == "energy" else None
        if pending:
            key, terms, expected, spread, count, amount = pending
            before = balance - amount
            effective = before < target
            full = rule["FullRelief"]
            relief = min(pressure, min(balance, target) * full // target - min(before, target) * full // target)
            if relief:
                base, epoch = pressure - relief, now
            surprise = max(-100, min(100, toward_zero((amount - expected) * 100, target)))
            mean = amount if not count else amount + toward_zero(expected - amount, 2)
            earned[key] = dict(at=now, terms=terms, gain=mean,
                               samples=count + 1, variance=(spread + abs(surprise)) // 2)
            require(view["Received"] == {
                "Need": rule["Need"], "FromTurn": i - 1, "Version": version, "Expected": expected,
                "Delta": amount, "EffortTicks": terms[1], "Relief": relief, "Surprise": surprise,
                "LearnedDelta": mean, "LearnedEffort": terms[1]
            }, (i, "unexplained receipt"))
            require(purpose["Update"]["Relief"] == relief and
                    purpose["Update"]["Phrase"] == "做一份" + jobs[key]["Title"], "wrong action credited")
            pending = None
            pressure -= relief
        verify_feedback(prior, part, habits, policy, effective=effective)
        current = next(n for n in moment["Needs"] if n["Key"] == rule["Need"])
        require(current["Internal"] == pressure, (i, "incorrect pressure"))
        known |= any(w["Source"] == rule["Source"] and w["Topic"] == rule["Topic"] for w in moment["Selected"])
        old = state
        state = ("Met" if balance >= target else "Short") if known else "Unknown"
        transition = ""
        if state == "Met" and old != state:
            transition = "Reached" if old == "Short" else "Confirmed"
            achieved.append(i)
        require(len(view["Readings"]) == len(profile["Criteria"]), "missing criterion")
        require([r for r in view["Readings"] if r["Need"] == rule["Need"]] == [{
            "Need": rule["Need"], "State": state, "Value": balance if known else None,
            "Remaining": max(0, target - balance) if known else None, "Version": version if known else 0,
            "Until": LIMIT if known else 0, "Transition": transition
        }], (i, "premature or outdated reading"))
        goal = next((g for g in purpose["Goals"] if g["Need"] == rule["Need"]), None)
        if goal:
            require((goal["Status"] == "Achieved") == (state == "Met"), "unjustified achievement")
        if state == "Met":
            require(purpose["Focus"] != rule["Need"], "pursuing a confirmed target")
        quoted = offers(part, jobs.values(), levels, balance, earned, rule, lifetime)
        wallet = part["Economy"]
        report = events[-1]["Latest"]
        if report["Stage"] == "Completed" and report["Action"] == "engage":
            version += 1
            known = False
            if wallet["Balance"] != balance:
                row = wallet["Recent"][-1]
                key = row["Job"]
                amount = jobs[key]["PayFen"]
                require(key in quoted, "unseen contract")
                terms, expected, spread, count = quoted[key]
                end = ticks(events[-1]["At"])
                require(end - now == terms[1], "work duration")
                ledger.append(dict(Number=len(ledger) + 1, Job=key, Fen=amount, At=end))
                payments.append((i, key, amount))
                balance += amount
                pending = (key, terms, expected, spread, count, amount)
            else:
                updated = {s["Name"]: s["Level"] for s in wallet["Skills"]}
                skill, = [s for s in levels if levels[s] != updated[s]]
                require("练习" + skill in visible(part), "unexpected training")
                levels[skill] += 1
        require(wallet["Balance"] == balance and wallet["Recent"] == ledger[-16:] and
                {s["Name"]: s["Level"] for s in wallet["Skills"]} == levels, "unexplained ledger change")
        prior = part
    return payments, achieved


def check_variations(records):
    # 只用每条最终长档核对正式用量。其余中断和旧版试跑只有日志计量，不混入重演结果。
    with (BASE / "usage.csv").open(encoding="utf8", newline="") as source:
        rows = list(csv.DictReader(source))
    archived = []
    for row in rows:
        require(int(row["hit"]) + int(row["miss"]) == int(row["prompt"]), "usage breakdown")
        if row["status"] != "archive":
            continue
        pair = row["run"], row["channel"]
        archived.append(pair)
        meter = records[pair[0]][pair[1]]
        require([meter[k] for k in ("Reported", "Prompt", "Completion", "Hit", "Miss")] ==
                [int(row[k]) for k in ("reported_calls", "prompt", "completion", "hit", "miss")], "usage mismatch")
    require(sorted(archived) == sorted(("deepseek" + suffix, ch) for suffix in ONLINE for ch in ("Role", "Meaning")),
            "duplicate or missing summary")
    # 只换工资的对照保持岗位、时间与资格不变，结算后第一个窗口故意还没有看到新余额。
    variants = [records["offline-" + tag]["Parts"] for tag in ("small", "half", "full")]
    for parts, repeats, relief, gap in zip(variants, (24, 2, 1), (2, 35, 70), (2300, 1200, 0)):
        first, receipt, read = (parts[i]["Valuation"] for i in (0, 3, 4))
        require(first["Choices"][0]["Repetitions"] == repeats, "value did not drive plan length")
        require(receipt["Received"]["Relief"] == relief and receipt["Readings"][0]["State"] == "Unknown",
                "personal progress conflated with current balance")
        require(read["Readings"][0]["Remaining"] == gap and not read["Received"], "second reinforcement")

    left, right = (records["deepseek-offer-" + key] for key in ("a", "b"))
    require(left["Profile"] == right["Profile"], "profile drift")
    require([j["PayFen"] for j in left["Jobs"]] == [j["PayFen"] for j in reversed(right["Jobs"])],
            "not a pay swap")
    for a, b in zip(left["Jobs"], right["Jobs"]):
        require({**a, "PayFen": b["PayFen"]} == b, "changed job characteristics")
    for rec in (left, right):
        desired = max(rec["Jobs"], key=lambda j: j["PayFen"])
        require(rec["Parts"][0]["Purpose"]["Steps"] == ["做一份" + desired["Title"]], "recommendation")
        row, = rec["Parts"][-1]["Economy"]["Recent"]
        require((row["Job"], row["Fen"]) == (desired["Id"], 2400), "unconfirmed work")
    for tag in ("offline-forecast", "deepseek-forecast"):
        rec = records[tag]
        first, second = rec["Parts"][-1]["Economy"]["Recent"]
        require((first["Fen"], second["Fen"]) == (300, 1200), "pay forecast counterexample")
        reports = [p["Valuation"]["Received"] for p in rec["Parts"] if p["Valuation"]["Received"]]
        require((reports[0]["Expected"], reports[0]["LearnedDelta"], reports[0]["Surprise"]) == (1800, 300, -62),
                "missed disappointment")
        updated = next(p for p in rec["Parts"] if any(c["Samples"] for c in p["Valuation"]["Choices"]))
        best, other = sorted(updated["Valuation"]["Choices"], key=lambda c: -c["Net"])
        require(best["Delta"] == 1200 and other["Delta"] == 300 and other["Confidence"] == 75
                and other["Risk"] > 0 and updated["Purpose"]["Steps"][0] == best["Phrase"], "no repricing")
    day = records["offline-away"]["Parts"]
    require(day[3]["Purpose"]["Review"] and day[3]["Valuation"]["Received"]["FromTurn"] == 3,
            "missed delayed result")
    for name in ("offline-review", "deepseek-review"):
        windows = records[name]["Parts"]
        require(any(p["Purpose"]["Route"] == "Recheck" for p in windows), "no tentative re-evaluation")
        require(any(p["Run"]["Events"][-1]["Latest"]["Stage"] == "Blocked" for p in windows),
                "missing reservation without attempt")
    receipts = [p["Valuation"]["Received"] for p in records["deepseek-review"]["Parts"]]
    require([(r["Expected"], r["Delta"]) for r in receipts if r and r["Need"] == "energy"] ==
            [(-1, 0), (0, -1)], "recovery should require new evidence")
    life = records["deepseek"]["Parts"]
    require([p["Valuation"]["Turn"] for p in life if p["Valuation"]["Received"]] == [12, 18]
            and life[19]["Valuation"]["Readings"][0]["Transition"] == "Confirmed",
            "two genuine payments followed by visible completion")
    resumed = records["deepseek-dual"]["Parts"]
    pending = resumed[-1]
    require(len(resumed) == 14 and resumed[12]["Valuation"]["Received"]["FromTurn"] == 12 and
            pending["Valuation"]["Received"] is None and pending["Economy"]["Balance"] == 2400 and
            any(r["Need"] == "security" and r["Remaining"] == 1200 for r in pending["Valuation"]["Readings"]),
            "resumed receipt lost, repeated, or conflated with next payment")


def reject_changes(record, temp):
    dest = temp / "altered.json"
    root = ("Parts", 3, "Valuation", "Received")
    choice = ("Parts", 4, "Valuation", "Choices", 0)
    changes = [(root + (k,), -123) for k in ("Delta", "FromTurn", "Expected", "EffortTicks", "Version",
                                               "Surprise", "Relief", "LearnedDelta", "LearnedEffort")]
    changes += [(choice + (k,), -123) for k in ("Samples", "Risk", "Repetitions", "Benefit", "Cost", "Net")]
    changes += [
        (("Parts", 3, "Valuation", "Readings", 0, "Value"), 300),
        (("Parts", 4, "Valuation", "Readings", 0, "Remaining"), 0),
        (("Parts", 4, "Valuation", "Readings", 0, "Transition"), "Reached"),
        (("Parts", 4, "Purpose", "Goals", 0, "Status"), "Achieved"),
        (("Parts", 2, "Run", "Events", -1, "Latest", "OperationKey"), 888),
        (("Parts", 2, "Economy", "Recent", 0, "Fen"), 1800),
        (("Profile", "Criteria", 0, "Target"), 2401),
        (("Jobs", 0, "PayFen"), 310),
        (("Jobs", 0, "EstimatedPayFen"), 1700),
    ]
    for path, value in changes:
        changed = deepcopy(record)
        node = changed
        for entry in path[:-1]:
            node = node[entry]
        require(node[path[-1]] != value, "ineffective tamper test")
        node[path[-1]] = value
        dest.write_text(json.dumps(changed, ensure_ascii=False), encoding="utf8")
        execute("--replay", dest, error="与记录不同")
    forbidden = temp / "forbidden.json"
    execute("--resume", dest, "--rounds", 1, "--record", forbidden, error="与记录不同")
    require(not forbidden.exists(), "resumed a forged contract")
    return len(changes) + 1


def reject_inputs(temp):
    dest, profile, jobs = [temp / name for name in ("invalid.json", "profile.json", "jobs.json")]
    profile.write_text(json.dumps(load(BASE / "offline.json")["Profile"]), encoding="utf8")
    invalid = [
        (("--planning", "--jobs", BASE / "small.json"), "仅用于"),
        (("--baseline", "--jobs", BASE / "small.json"), "仅用于"),
        (("--motivation", "--jobs", BASE / "small.json"), "仅用于"),
        (("--planning", "--profile", profile), "不接受"),
        (("--planning", "--motivation"), "不能与"),
        (("--resume", BASE / "offline.json", "--jobs", jobs), "继承"),
        (("--jobs", BASE / "small.json", "--jobs", BASE / "full.json"), "选项不能重复"),
        (("--jobs", jobs), "缺失"),
    ]
    for args, why in invalid:
        execute(*args, "--record", dest, error=why)
        require(not dest.exists(), "created illegal record")
    invalid_jobs = [
        ("[]", "参数无效"), ('[{"Id":"a","Id":"b"}]', "重复字段"),
        ('[{"unknown":1}]', "结构或字段无效"), ("null", "缺失"),
        (json.dumps(load(BASE / "offer-a.json") * 2), "参数无效"),
        (json.dumps([{**load(BASE / "small.json")[0], "EstimatedPayFen": 0}]), "参数无效"),
    ]
    for raw, why in invalid_jobs:
        jobs.write_text(raw, encoding="utf8")
        execute("--jobs", jobs, "--record", dest, error=why)
        require(not dest.exists(), "accepted invalid jobs")
    return len(invalid) + len(invalid_jobs)


def main():
    records, totals = {}, []
    with TemporaryDirectory() as directory:
        tmp = Path(directory)
        for prefix, variants in (("offline", OFFLINE), ("deepseek", ONLINE)):
            live = prefix == "deepseek"
            for suffix in variants:
                name = prefix + suffix
                source = BASE / (name + ".json")
                data = records[name] = load(source)
                require(data["Source"] == ("DeepSeek" if live else "Offline"), "wrong source")
                args = ["--minutes", data["Minutes"], "--rounds", data["Rounds"]]
                if suffix == "-away":
                    args += ["--away", 3, 24]
                elif suffix in ("-dual", "-review"):
                    profile = BASE / (suffix[1:] + ".json")
                    require(data["Profile"] == load(profile) and data["Jobs"] == load(BASE / "half.json"),
                            "wrong dual configuration")
                    args += ["--profile", profile, "--jobs", BASE / "half.json", "--away", 1,
                             2 if suffix == "-dual" else 3]
                elif suffix:
                    table = BASE / (suffix[1:] + ".json")
                    require(data["Jobs"] == load(table), "wrong job table")
                    args += ["--jobs", table]
                require("重演一致" in execute("--replay", source), "replay failed")
                if not live:
                    fresh = tmp / source.name
                    execute("--valuation", *args, "--record", fresh)
                    require(data == load(fresh), "offline result drift")
                count = verify_parts(data, allow_blocked=suffix == "-review")
                payments, achieved = verify_value(data)
                totals.append(verify_usage(data))
                print(f"{name}  turns={len(data['Parts'])}  completed={count}  payments={payments}  met={achieved}")
        check_variations(records)
        # 用真实样例中的在办阶段和续跑切点，验证交接前不能学，恢复后只能学一次。
        short, joined, pending = (tmp / (stem + ".json") for stem in ("prefix", "joined", "busy"))
        execute("--valuation", "--rounds", 3, "--minutes", 60, "--jobs", BASE / "forecast.json", "--record", short)
        execute("--resume", short, "--rounds", 5, "--record", joined)
        require(load(joined) == records["offline-forecast"], "fresh and resumed results differ")
        execute("--valuation", "--minutes", 12, "--rounds", 4, "--record", pending)
        busy = load(pending)
        verify_parts(busy, allow_in_flight=True)
        require(busy["Parts"][-1]["Run"]["Next"]["Mode"] == "Activity" and
                verify_value(busy) == ([], []), "in-flight reward")
        altered = reject_changes(records["offline-forecast"], tmp)
        invalid = reject_inputs(tmp)
    calls, prompt, completion, hit, miss = map(sum, zip(*totals))
    print(f"DeepSeek unique archived calls={calls} prompt={prompt} completion={completion} "
          f"hit={hit} miss={miss} hit-rate={hit/prompt:.2%}")
    print(f"PASS {len(records)} replays, {len(OFFLINE)} offline rebuilds, resumed prefix, unpaid in-flight, "
          f"{altered} forged records and {invalid} invalid inputs rejected.")


if __name__ == "__main__":
    main()
