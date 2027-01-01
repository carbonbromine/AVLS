"""第十二阶段。逐轮复算本人在选择前能知道的自我倾向，独立对照业务事实和后续计划。只做离线验收。"""
from collections import Counter, defaultdict
from copy import deepcopy
import json
from pathlib import Path
import re
from tempfile import TemporaryDirectory

from verify_life_loop import DATA, execute, load, require, ticks
from verify_motivation import verify_usage
from verify_portfolio import verify as verify_progress
from verify_resumption import MINUTE, SECOND, decision

BASE = DATA / "reflection"
DAY = 1440 * MINUTE
CLASS = {"Completion", "TimedCompletion", "Overrun", "Lapse", "RoundTrip", "Shortfall"}


def divide(n, d):
    """有符号误差采用朝零截断，不能用浮点数折算再取整。"""
    return abs(n) // abs(d) * (-1 if (n < 0) != (d < 0) else 1)


def scope(row):
    return row["Aspect"], (row.get("Yield") or {}).get("Need")


def model(policy, samples, context, now):
    """先按量纲分组，再由新至旧逐项累计。调整前后的误差只比较同一个原键。"""
    bins = defaultdict(list)
    for sample in samples:
        bins[scope(sample)].append(sample)
    days = DAY * policy["MemoryDays"]
    rows = []
    for (aspect, need), entries in sorted(bins.items()):
        ok = bad = positive = negative = total = bias = similar = useful = 0
        for later, event in enumerate(reversed(entries)):
            same = event["Context"] == context
            similar += same
            freshness = (days - (now - event["At"])) * 100 // days
            weight = freshness * (4 if same else 2) // (later + 4)
            total += weight
            useful += weight > 0
            before = event["Observed"] - event["Baseline"]
            after = event["Observed"] - event["Prediction"]
            bias += before * weight
            if abs(after) < abs(before):
                ok += 1
                positive += weight
            if abs(after) > abs(before):
                bad += 1
                negative += weight
        gain = policy["Adaptation"] * (200 + positive) // (200 + max(positive, negative))
        shift = divide(bias * gain, 100 * (200 + total)) if useful >= policy["MinimumSamples"] else 0
        low, high = (-20, 20) if aspect in ("Completion", "TimedCompletion") else (0, 60)
        rows.append(dict(Aspect=aspect, Samples=len(entries), Similar=similar, Error=divide(bias, total or 1),
                         Improved=ok, Worsened=bad, Adjustment=max(low, min(high, shift)), Need=need))
    return rows


def inspect_window(profile, past, part):
    used = part["Reflection"]["Last"]
    choice = decision(part)
    now, reply = ticks(choice["At"]), choice["Decision"]
    require((used["Turn"], used["At"], used["Watching"]) ==
            (reply["Turn"], now, choice["Cause"] == "Reconsider"), "wrong decision instant")
    rule = profile["Reflection"]
    calculated = model(rule, past, used["Context"], now)
    require(used["Findings"] == calculated, (used["Turn"], "self-model used future or wrong evidence"))
    changes = {f["Aspect"]: f["Adjustment"] for f in calculated if not f["Need"]}
    reserve, earlier = changes.get("Overrun", 0), changes.get("Lapse", 0)
    doubt = max(0, -changes.get("Completion", 0), -changes.get("TimedCompletion", 0))
    urgency = min(50, max(doubt * 2, reserve, earlier))
    interval = (profile["Planning"]["ReviewMinutes"] * (100 - urgency) + 99) // 100
    require((used["Reserve"], used["Earlier"], used["ReviewMinutes"], used["SwitchCaution"]) ==
            (reserve, earlier, interval, changes.get("RoundTrip", 0) // 3), "wrong strategy")
    if rule["Adaptation"] == 0:
        require(not used["Voice"] and not any(f["Adjustment"] for f in calculated), "observer intervened")
    if not used["Watching"]:
        require(used["Context"] == part["Purpose"]["Context"] and
                used["Voice"] in part["Purpose"]["Voice"], "invented feeling or self-appraisal")
    require(used["Voice"] in reply["Experience"], "reflection missing from actor view")
    private = r"OperationKey|Adjustment|ReflectionPolicy|TimedCompletion|FromTurn|BudgetedDelta|SwitchCaution"
    require(not re.search(private, reply["Experience"]) and
            not re.search(private, json.dumps(reply["Interpretation"])), "leaked strategy to model")
    estimated = {f["Need"]: f["Adjustment"] for f in calculated if f["Aspect"] == "Shortfall"}
    for q in part.get("Valuation", {}).get("Choices", []):
        reading, = [v for v in part["Valuation"]["Readings"] if v["Need"] == q["Need"]]
        amount = q["Delta"]
        if amount and amount > 0 and reading["State"] == "Short":
            percentage = estimated.get(q["Need"], 0) // (1 + q["Samples"])
            planned = amount - amount * percentage // 100
            require(q.get("BudgetedDelta") == (planned if planned != amount else None), "applied twice")
            require(q["Repetitions"] == (reading["Remaining"] + planned - 1) // planned, "wrong repetition budget")
        require(q["Net"] == divide(q["Benefit"] * q["Confidence"], 100) - q["Risk"] - q["Cost"],
                "wrong personal value")
    return used


def evidence(record, event, decisions, pauses, completed, switches, retrievals, away):
    """从已确认的业务凭据和实际消费窗口重新取证，不能从汇总分值反推真假。"""
    k, aspect, at = event["OperationKey"], event["Aspect"], event["At"]
    turn = event["FromTurn"]
    original = decisions[turn]
    own = original["Reflection"]["Last"]
    raw, final, observed = event["Baseline"], event["Prediction"], event["Observed"]
    require(aspect in CLASS and turn > 0 and k > 0 and own["At"] <= at, "impossible sample")
    if aspect in ("RoundTrip", "Lapse"):
        origin, paused = pauses[k]
        require(turn == origin and event["Context"] == paused["Context"] and raw == 0, "wrong pause source")
        expected = next((q["Adjustment"] for q in paused["Findings"] if q["Aspect"] == aspect), 0)
        if aspect == "Lapse":
            aided = retrievals[k, at]
            why = "Aided" if aided else "Accessible"
        else:
            aided = switches[k, at]
            why = "DirectReturn" if aided else "OtherAttempt"
        require((event["Basis"], observed, final) == (why, 100 if aided else 0, expected), "invented return")
        return
    require(event["Context"] == own["Context"] and (turn, at) == completed[k], "wrong outcome attribution")
    if aspect in ("Completion", "TimedCompletion"):
        shift = next((q["Adjustment"] for q in own["Findings"] if q["Aspect"] == aspect), 0)
        require(event["Basis"] == "Succeeded" and observed == 100 and final == min(100, max(0, raw + shift)),
                "injected success or stale forecast")
    elif aspect == "Shortfall":
        value = event["Yield"]
        actual, anticipated, planned = (value[n] for n in ("Actual", "Expected", "Budgeted"))
        earned, = [x for x in record["Parts"][-1]["Economy"]["Recent"] if x["At"] == at]
        require(earned["Fen"] == actual and event["Basis"] == "Settled", "unpaid benefit")
        require(any(q["Need"] == value["Need"] and q["Delta"] == anticipated and
                    q.get("BudgetedDelta", q["Delta"]) == planned for q in original["Valuation"]["Choices"]),
                "changed earlier forecast after seeing the result")
        def miss(amount):
            return min(100, max(-100, divide((anticipated - amount) * 100, anticipated)))
        require((raw, final, observed) == (0, miss(planned), miss(actual)), "incorrect shortfall")
    elif aspect == "Overrun":
        effort = event["Expected"]
        require(effort > 0 and raw == 0 and final == own["Reserve"] and away[k] == event["Away"] and
                event["Spent"] + event["Away"] == at - own["At"], "unexplained delay attributed to self")
        delay = divide((event["Spent"] + away[k] - effort) * 100, effort)
        require(observed == min(100, max(-100, delay)), "wrong allowance")


def verify(record, protocol=8):
    require(record["Protocol"] == protocol and record["Source"] in ("Offline", "DeepSeek"), "protocol")
    # 多项排程继续独立求全排列，按本轮自评重算相邻事务的预留和下一次提醒。
    counts = verify_progress(record, protocol=protocol)
    policy = record["Profile"]["Reflection"]
    lifetime = policy["MemoryDays"] * DAY
    decisions, started, completed, pauses, last_pause = {}, {}, {}, {}, {}
    switches, retrievals, away, first = {}, {}, Counter(), {}
    samples, seen, last_key = [], set(), None
    for part in record["Parts"]:
        view = part["Reflection"]
        now, end = ticks(decision(part)["At"]), ticks(part["Run"]["Now"])
        samples = [row for row in samples if now - row["At"] < lifetime]
        used = inspect_window(record["Profile"], samples, part)
        decisions[used["Turn"]] = part
        counts["insights"] += bool(used["Voice"])
        counts["adjusted"] += any(f["Adjustment"] for f in used["Findings"])
        require(view["At"] == end, "wrong observation time")
        frame = part["Portfolio"]["Last"]
        for t in frame["Ranked"]:
            k = t["Work"]["OperationKey"]
            if k in frame["Reminded"]:
                retrievals[k, now] = t["Dormant"]
        for step in part["Run"]["Events"]:
            r, at = step["Latest"], ticks(step["At"])
            k, status = r["OperationKey"], r["Stage"]
            if step.get("Decision") and status == "Paused":
                pauses[k] = started[k], used
                last_pause[k] = at
            if step.get("Decision") and status == "Resumed":
                switches[k, at] = last_key == k
                away[k] += at - last_pause[k]
                last_key = k
            if status in ("Running", "Accepted", "Completed") and k not in started:
                started[k] = r["Turn"]
                last_key = k
            if status == "Completed":
                completed[k] = started[k], at
        if view["Current"]:
            forecast = view["Current"]
            k = forecast["OperationKey"]
            require(k not in completed and forecast["FromTurn"] == started[k] and
                    first.setdefault(k, forecast) == forecast, "rewritten forecast")
        samples = [s for s in samples if end - s["At"] < lifetime]
        for sample in view["Recent"]:
            key = scope(sample), sample["OperationKey"]
            if key in seen:
                continue
            require(now <= sample["At"] <= end, "evidence arrived out of order")
            evidence(record, sample, decisions, pauses, completed, switches, retrievals, away)
            seen.add(key)
            group = [s for s in samples if scope(s) == scope(sample)]
            limit = 6 if sample["Aspect"] == "Shortfall" else 12
            if len(group) == limit:
                samples.remove(group[0])
            samples.append(sample)
            counts[sample["Aspect"]] += 1
        require(view["Retained"] == len(samples) and samples[-6:] == view["Recent"], "retention drift")
    require(counts["Completion"] + counts["TimedCompletion"] == len(completed), "lost attempts")
    return counts


def config(name):
    return BASE / f"{name}.input.json"


def income(profile):
    return ("--start", 0, 0, 965, "--minutes", 45, "--projects", config("projects"),
            "--jobs", config("jobs"), "--profile", config(profile))


def interests(profile):
    return ("--start", 44, 119, 120, "--minutes", 90, "--projects", DATA / "portfolio/personal-projects.input.json",
            "--profile", config(profile))


def work(profile):
    return ("--start", 0, 0, 240, "--minutes", 100, "--projects", DATA / "portfolio/work-projects.input.json",
            "--jobs", DATA / "interruption/long.json", "--profile", config(profile))


OFFLINE = {"default": ("--reflection", "--minutes", 50), "discovery": income("judgment"), "audit": income("audit"),
           "adaptive": interests("interests"), "witness": interests("witness"),
           "parallel": work("professional"), "aided": work("rising"),
           "overnight": ("--reflection", "--minutes", 50, "--away", 6, 24),
           "overnight-brief": ("--minutes", 50, "--away", 6, 24, "--profile", config("oneday"))}
LIVE = {"live-adjust": (income("judgment"), 30, 29), "live-control": (income("audit"), 30, 26),
        "live-carry": (work("professional"), 30, 26), "live-doubt": (income("doubt"), 9, 9)}


def rebuild(name, record, tmp):
    args = OFFLINE[name]
    for n in range(0, record["Rounds"], 12):
        output = tmp / f"{name}-{n}.json"
        execute(*args, "--rounds", 12, "--record", output)
        data = load(output)
        require(data["Parts"] == record["Parts"][:n+12], (name, "prefix drift"))
        args = ("--resume", output)
    require(data == record and data["Parts"][-1]["Run"]["Stop"] == "Horizon", "offline rebuild diverged")


def compare(records):
    # 关闭策略和初始偏向，全部第七版业务及本人表态必须逐轮保持一致。
    baseline = deepcopy(records["witness"])
    baseline["Protocol"] = 7
    del baseline["Profile"]["Reflection"]
    for p in baseline["Parts"]:
        del p["Reflection"]
    require(baseline == load(DATA / "portfolio/competition.json"), "passive observation changed old decisions")
    for left, right, key, value in (("adaptive", "witness", "Adaptation", 0),
                                    ("discovery", "audit", "Adaptation", 0),
                                    ("live-adjust", "live-control", "Adaptation", 0),
                                    ("live-adjust", "live-doubt", "Optimism", -25),
                                    ("overnight", "overnight-brief", "MemoryDays", 1)):
        a, b = records[left], records[right]
        expected = deepcopy(a["Profile"])
        expected["Reflection"][key] = value
        require(expected == b["Profile"] and all(a[k] == b[k] for k in ("Jobs", "Projects", "Minutes", "Initial")),
                "uncontrolled input difference")

    # 同一份生活史跨过一天。原做法学习和实际余额仍在，只有自我评估能否沿用不同。
    kept, lost = (records[n]["Parts"] for n in ("overnight", "overnight-brief"))
    require(kept[:6] == lost[:6] == records["default"]["Parts"][:6] and
            kept[6]["Purpose"]["Experience"] == lost[6]["Purpose"]["Experience"] and
            kept[6]["Economy"] == lost[6]["Economy"], "not the same personal history")
    for run, mass, current, alternative, called in ((kept, 9, 55, 6, False), (lost, 0, 40, 9, True)):
        first = run[6]["Reflection"]["Last"]
        require(first["At"] == run[5]["Reflection"]["At"] + DAY and
                sum(f["Samples"] for f in first["Findings"]) == mass, "stale evidence after a day")
        watch = run[6]["Run"]["Events"][2]["Watch"]
        require((watch["Current"]["Net"], watch["Best"]["Advantage"], watch["Margin"]) == (current, alternative, 6)
                and (watch["Turn"] > 0) == called == watch["PreferSwitch"], "different interruption threshold")
    require(decision(lost[7])["Latest"]["Stage"] == "Stopped" and
            kept[6]["Run"]["Events"][-1]["Latest"]["Stage"] == "Completed", "wrong interrupted action")

    # 同一背景下，额外的自信也可能引出一次没有收益的折返。不要以最好结局验收。
    rows = [records[n]["Parts"] for n in ("adaptive", "witness")]
    require(all(decision(p)["Latest"] == decision(q)["Latest"] for p, q in zip(rows[0][:30], rows[1][:30])),
            "different history before comparison")
    for parts, stage, cost, advantage in zip(rows, ("Paused", "Continued"), (11, 8), (5, 2)):
        watch = parts[29]["Run"]["Events"][-1]["Watch"]
        require(watch["Current"]["Effort"] == 37 * SECOND and watch["Best"]["DelayCost"] == cost and
                watch["Pause"]["Advantage"] == advantage and decision(parts[30])["Latest"]["Stage"] == stage,
                "did not reach the switch threshold comparison")
    a, b = map(decision, rows[0][30:32])
    require(b["Latest"]["Stage"] == "Resumed" and b["Latest"]["OperationKey"] == a["Latest"]["OperationKey"]
            and ticks(b["At"]) - ticks(a["At"]) == 2 * SECOND, "unexpectedly productive pause")

    # 两条在线轨迹无需逐字同答。前四轮核对实际可见凭据，第五轮比较同一缺口的估值。
    x, y, z = [records[n]["Parts"] for n in ("live-adjust", "live-control", "live-doubt")]
    require(all(p["Reflection"]["Recent"] == q["Reflection"]["Recent"] and
                p["Economy"] == q["Economy"] == r["Economy"] for p, q, r in zip(x[:4], y[:4], z[:4])),
            "different evidence")
    for run, initial, confidence, budget, repeat in ((x, 50, 93, 258, 7), (y, 50, 75, 300, 6), (z, 25, 70, 258, 7)):
        price, count = run[4]["Valuation"]["Choices"]
        require(decision(run[4])["At"] == "09:07:04" and run[0]["Valuation"]["Choices"][0]["Confidence"] == initial
                and (price["Delta"], count["Delta"], count["Confidence"]) == (400, 300, confidence)
                and (count.get("BudgetedDelta", count["Delta"]), count["Repetitions"]) == (budget, repeat),
                "miscalibrated repetition")
    effect = {q["Aspect"]: q for q in x[12]["Reflection"]["Last"]["Findings"]}
    require(effect["TimedCompletion"]["Improved"] == effect["Shortfall"]["Worsened"] == 2 and
            [x[i]["Valuation"]["Choices"][0]["BudgetedDelta"] for i in (4, 8, 12)] == [344, 384, 396],
            "no feedback on the strategy itself")
    for run, n in ((x, 25), (y, 24)):
        reading = run[n]["Valuation"]["Readings"][0]
        require(reading["State"] == "Met" and reading["Value"] == 2700 and
                run[n]["Purpose"]["Goals"][0]["Status"] == "Achieved", "missing settled progress")

    # 两次同长度的实际劳动。暂停、接续和途中的新经验都不能覆盖出发时的估计。
    workday = records["live-carry"]["Parts"]
    current = workday[16]["Reflection"]["Current"]
    require(current == workday[1]["Reflection"]["Current"] and current["Confidence"] == 50, "rewrote estimate")
    for n, turn, away in ((20, 2, 1103), (25, 25, 0)):
        sample, = [q for q in workday[n]["Reflection"]["Recent"]
                   if q["Aspect"] == "Overrun" and q["FromTurn"] == turn]
        require((sample["Spent"], sample["Away"]) == (2400 * SECOND, away * SECOND), "counted absence as work")
    require([(workday[n]["Reflection"]["Last"]["Reserve"], workday[n]["Reflection"]["Last"]["ReviewMinutes"])
             for n in (20, 24, 25)] == [(5, 342), (8, 332), (3, 350)], "missing recalibration")


def variants(records, tmp):
    split, result = tmp / "part.json", tmp / "end.json"
    execute(*OFFLINE["discovery"], "--rounds", 5, "--record", split)
    execute("--resume", split, "--rounds", 7, "--record", result)
    require(load(result)["Parts"] == records["discovery"]["Parts"][:12], "segmentation changed self-model")
    # 同一量纲的两个不同机会，改变名称与职业，仍应生成相同的偏差证据。
    jobs = load(config("jobs"))
    for i, job in enumerate(jobs):
        job.update(Title=f"校勘第{i+1}版", Skill=f"校勘{i+1}")
    path, other = tmp / "other-jobs.json", tmp / "other.json"
    path.write_text(json.dumps(jobs, ensure_ascii=False), encoding="utf-8")
    execute(*(path if x == config("jobs") else x for x in OFFLINE["discovery"]), "--rounds", 12, "--record", other)
    alt = load(other)
    require([p["Reflection"] for p in alt["Parts"]] ==
            [p["Reflection"] for p in records["discovery"]["Parts"][:12]], "depended on job wording")


def reject(records, tmp):
    path, sink = tmp / "bad.json", tmp / "not-written.json"

    def write(doc):
        path.write_text(json.dumps(doc, ensure_ascii=False), encoding="utf-8")

    for field in ("Adjustment", "Improved", "Voice", "ReviewMinutes", "Actual", "FromTurn", "BudgetedDelta",
                  "Missing", "Protocol", "Profile", "Current"):
        data = deepcopy(records["live-carry" if field == "Current" else "live-adjust"])
        part = data["Parts"][4]
        frame = part["Reflection"]
        error = "与记录不同"
        if field in ("Adjustment", "Improved"):
            frame["Last"]["Findings"][1][field] += 1
        elif field == "Voice":
            frame["Last"]["Voice"] = "我记得很清楚。"
        elif field == "ReviewMinutes":
            frame["Last"][field] += 1
        elif field == "Actual":
            frame["Recent"][1]["Yield"][field] += 1
        elif field == "FromTurn":
            frame["Recent"][0][field] += 1
        elif field == "BudgetedDelta":
            part["Valuation"]["Choices"][0][field] += 1
        elif field == "Current":
            data["Parts"][16]["Reflection"][field]["Confidence"] += 1
        else:
            if field == "Missing":
                del part["Reflection"]
            elif field == "Protocol":
                data[field] = 7
            else:
                del data[field]["Reflection"]
            error = "协议、来源或分段无效"
        write(data)
        execute("--replay", path, error=error)
    data = deepcopy(records["default"])
    data["Parts"] = data["Parts"][:12]
    data["Rounds"] = 12
    data["Parts"][-1]["Reflection"]["Retained"] += 1
    write(data)
    execute("--resume", path, "--rounds", 1, "--record", sink, error="与记录不同")
    for field, value in (("MemoryDays", 0), ("MinimumSamples", 1), ("Adaptation", 101), ("Optimism", 31)):
        profile = load(config("interests"))
        profile["Reflection"][field] = value
        write(profile)
        execute("--profile", path, "--projects", DATA / "portfolio/personal-projects.input.json",
                "--record", sink, error="参数无效")
    raw = json.dumps(load(config("interests")))
    path.write_text(raw.replace('"MemoryDays":', '"MemoryDays":14,"MemoryDays":'), encoding="utf-8")
    execute("--profile", path, "--record", sink, error="重复字段")
    execute("--profile", config("interests"), "--portfolio", "--record", sink, error="只接受第七版")
    require(not sink.exists(), "invalid setup or history produced a new record")


def totals(meters):
    good = list(map(sum, zip(*meters)))
    require(good == [187, 955231, 8151, 797696, 157535], "accepted meter")
    raw = (BASE / "invalid-meaning.txt").read_text(encoding="utf-8")
    rows = re.findall(r"输入 (\d+)，输出 (\d+)，缓存命中 (\d+)，未命中 (\d+).*?有明细 (\d+)/(\d+) 次", raw)
    require("Incomplete InvalidMeaning" in raw and len(rows) == 2, "missing failed segment")
    for prompt, output, hit, miss, detail, calls in rows:
        require(detail == calls and int(prompt) == int(hit) + int(miss), "incomplete segment meter")
        meters.append(list(map(int, (calls, prompt, output, hit, miss))))
    # 已作废的五轮只记录相对共同前缀的增量。禁止将重用的头九轮再次计入。
    extra = load(BASE / "superseded.json")
    for row in (extra["Role"], extra["Meaning"]):
        require(row["Calls"] == row["Reported"] and row["Hit"] + row["Miss"] == row["Prompt"] and
                row["Total"] == row["Prompt"] + row["Completion"], "superseded meter")
        meters.append([row[k] for k in ("Calls", "Prompt", "Completion", "Hit", "Miss")])
    all_calls = list(map(sum, zip(*meters)))
    require(all_calls == [212, 1116461, 9106, 932224, 184237], "all calls")
    print("accepted", good, "including failed and superseded", all_calls)


def main():
    records, meters = {}, []
    with TemporaryDirectory() as folder:
        tmp = Path(folder)
        for name in (*OFFLINE, *LIVE):
            path = BASE / f"{name}.json"
            record = records[name] = load(path)
            stats = verify(record)
            meters.append(verify_usage(record))
            report = execute("--replay", path)
            require("重演一致" in report and "选择前自评" in report and "段末可用反思依据" in report,
                    "no verified replay or self-assessment")
            if name in LIVE:
                args, budget, turns = LIVE[name]
                _, dry, awake, delay, _, duration, _, projects, _, jobs, _, profile = args
                require(record["Source"] == "DeepSeek" and record["Profile"] == load(profile) and
                        record["Projects"] == load(projects) and record["Jobs"] == load(jobs) and
                        record["Initial"] == dict(DryMinutes=dry, AwakeMinutes=awake, DeliveryTicks=delay * SECOND)
                        and (record["Minutes"], record["Rounds"], len(record["Parts"])) == (duration, budget, turns)
                        and record["Parts"][-1]["Run"]["Stop"] == ("TurnLimit" if name == "live-doubt" else "Horizon"),
                        "wrong live settings")
            else:
                require(record["Source"] == "Offline", "unexpected charges")
                rebuild(name, record, tmp)
            print(name, dict(stats))
        compare(records)
        variants(records, tmp)
        reject(records, tmp)
    totals(meters)


if __name__ == "__main__":
    main()
