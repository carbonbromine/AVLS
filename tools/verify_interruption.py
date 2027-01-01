"""从空实例重演在办观察和表态，再独立核对时间、取舍、结算、学习归属和恢复切点。全程离线。"""
from collections import Counter
from copy import deepcopy
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_life_loop import DATA, execute, load, require, ticks
from verify_motivation import verify_usage

BASE = DATA / "interruption"
SECOND = 10_000_000
MINUTE = SECOND * 60
OFFLINE = {
    "default": (10, 25, None, None),
    "long": (8, 60, (89, 0, 1800), "long"),
    "quick": (8, 60, (89, 0, 1800), "quick"),
    "sleep": (10, 65, (0, 238, 180), None),
    "blocked": (10, 60, (89, 119, 600), "long"),
}
LIVE = {"default": None, "long": "long", "brief": "brief", "strain": "thin", "strain-brief": "thin-brief"}


def first(part):
    return part["Run"]["Events"][0]


def last(part):
    return part["Run"]["Events"][-1]


def check_watch(w, event, start, profile):
    """按本组样例给出的真实参与区间重算。受阻的那次正好在失去资源时表态，此前一直有效。"""
    now = ticks(event["At"])
    policy = profile["Engagement"]
    pulse, current, best = w["Pulse"], w["Current"], w["Best"]
    require(w["At"] == now and w["Cause"] == event["Cause"] and w["FromTurn"] == event["Latest"]["Turn"],
            "wrong observation boundary")
    require(w["Width"] >= len(w["Selected"]) and len({(t["Source"], t["Topic"]) for t in w["Selected"]})
            == len(w["Selected"]), "attention")
    require(0 < pulse["Effective"] == now - start < pulse["Expected"] and
            current["Effort"] == pulse["Expected"] - pulse["Effective"], "wrong remaining effort")
    require(event["Latest"]["OperationKey"] == pulse["OperationKey"] and
            pulse["Passive"] == (event["Latest"]["Stage"] == "Accepted") and
            (not pulse["Passive"] or not (pulse["Engaged"] or pulse["CanInterrupt"])) and
            (pulse["CanInterrupt"] or not w["Turn"]), "wrong participant authority")
    persistence = profile["Persistence"] // 2
    friction = policy["SwitchCost"] + max(0, persistence - persistence * (now - start) // (4 * MINUTE))
    require(w["Friction"] == friction and w["Margin"] == policy["Margin"], "policy")
    for prospect in [current] + ([best["Other"]] if best else []):
        price = next((c["TimeWeight"] for c in profile["Criteria"] if c["Need"] == prospect["Need"]), 24)
        t = prospect["Effort"]
        require(prospect["Cost"] == price * t // (t + 30 * MINUTE) and
                prospect["Net"] == prospect["Benefit"] - prospect["Cost"] - prospect["Risk"], "future cost")
    if best:
        other = best["Other"]
        require(other["Net"] > 0 and best["Until"] > now + 2 * SECOND and
                other["Phrase"] != current["Phrase"], "unavailable substitute")
        stalled = not (pulse["Passive"] or pulse["Engaged"])
        wait = max(current["Effort"], policy["ReviewMinutes"] * MINUTE if stalled else 0)
        expires = not stalled and best["Until"] <= now + wait
        patience = (1 + (100 - other["Pressure"]) // 4) * MINUTE
        loss = other["Net"] if expires else other["Net"] * wait // (wait + patience)
        require(best["AtRisk"] == expires and best["DelayCost"] == loss and
                best["Advantage"] == loss - current["Net"] - friction, "opportunity cost")
    require(w["PreferSwitch"] == bool(best and best["Advantage"] > policy["Margin"]), "preference")


def check_vote(part, watch):
    event = first(part)
    vote, decision = event["Latest"], event["Decision"]
    require(event["Cause"] == "Reconsider" and vote["Stage"] in ("Stopped", "Continued") and
            watch["Turn"] == decision["Turn"] and watch["At"] == ticks(event["At"]) and
            watch["Pulse"]["CanInterrupt"] and watch["Pulse"]["OperationKey"] == vote["OperationKey"] and
            watch["Voice"] in decision["Experience"] and decision["Interpretation"] is None and
            not any(part.get(k) for k in ("Purpose", "Moment", "Valuation", "Revision")), "unbound review")
    stopped = vote["Stage"] == "Stopped"
    require(decision["Intention"] == ("我决定中断当前行动" if stopped else "我决定继续当前行动"), "vote")
    if part["Agent"]:
        call, = part["Agent"]["Calls"]
        tool, = call["Tools"]
        require(part["Agent"]["View"]["Mode"] == "engaged" and call["Channel"] == "role" and
                tool["Name"] == call["Choice"] == "weigh" and not call["Text"] and
                json.loads(tool["Arguments"]) == {"choice": "interrupt" if stopped else "continue"}, "tool leak")
    else:
        require(stopped == watch["PreferSwitch"], "offline role")
    if stopped:
        require(len(part["Run"]["Events"]) == 1 and ticks(part["Run"]["Now"]) == watch["At"] + 2 * SECOND,
                "a stop cannot start a second action")


def check_return(part, old, review, paid):
    """普通决策窗口才消费上次终态。途中可能已征求过多次表态。"""
    now = ticks(first(part)["At"])
    turn = first(part)["Decision"]["Turn"]
    for section in ("Moment", "Purpose", "Valuation"):
        require((part[section]["At"], part[section]["Turn"]) == (now, turn), "wrong regular window")
    revision, update, receipt = part.get("Revision"), part["Purpose"]["Update"], part["Valuation"]["Received"]
    terminal = old and last(old)["Latest"]
    kind = terminal and {"Stopped": "Interrupted", "Interrupted": "Failed", "Completed": "Succeeded"}.get(terminal["Stage"])
    require(bool(update) == bool(kind) and bool(receipt) == bool(paid) and bool(revision) == bool(review),
            "unearned feedback")
    if update:
        require(update["Kind"] == kind and update["FromTurn"] == terminal["Turn"] and
                update["Settled"] == ticks(last(old)["At"]), "learned from the wrong turn")
        if kind == "Interrupted":
            require(not any(update[k] for k in ("Relief", "Reinforced", "Error")) and not receipt,
                    "voluntary stop learned as outcome")
    if receipt:
        require(receipt["FromTurn"] == update["FromTurn"] and receipt["Delta"] == paid and
                receipt["EffortTicks"] == update["Settled"] - update["Decided"], "wrong receipt")
    if revision:
        require(revision["FromTurn"] == update["FromTurn"] == review["FromTurn"] and
                revision["ReviewTurn"] == review["Turn"] and revision["At"] == now and revision["Turn"] == turn and
                revision["Interrupted"] == (kind == "Interrupted") and revision["Original"] == review["Current"]["Phrase"]
                and revision["Focus"] == part["Purpose"]["Focus"] and revision["Steps"] == part["Purpose"]["Steps"] and
                revision["Alternative"] == (review["Best"] or {}).get("Other", {}).get("Phrase"), "stale revision")


def verify(data):
    parts, profile = data["Parts"], data["Profile"]
    require(data["Protocol"] == 5 and 0 < len(parts) <= data["Rounds"] <= 24 and
            ticks(data["Delivery"]) - ticks(data["Start"]) == data["Initial"]["DeliveryTicks"], "header")
    now, counts = ticks(data["Start"]), Counter()
    target = now + data["Minutes"] * MINUTE
    balance = paid = 0
    previous = pending = reviewed = None
    keys, ledger = set(), []
    for i, part in enumerate(parts, 1):
        run, opening, end = part["Run"], first(part), last(part)
        events, following = run["Events"], run["Next"]
        decision, submitted, terminal = opening["Decision"], opening["Latest"], end["Latest"]
        require(decision["Status"] == "Committed" and decision["Turn"] == i and ticks(opening["At"]) == now and
                run["Turns"] == 1 and len(events) <= run["Steps"] <= 512 and ticks(run["Target"]) == target and
                following["Latest"] == terminal, "broken decision chain")
        require(not any(e.get("Decision") for e in events[1:]), "hidden vote")
        if not (previous and previous["Message"]["Read"]):
            require("晚点我想去河边散步" not in decision["Experience"], "message before reading")
        if pending:
            check_vote(part, pending)
            reviewed, pending = pending, None
            counts[submitted["Stage"]] += 1
        else:
            check_return(part, previous, reviewed, paid)
            counts["revised"] += int(bool(reviewed))
            reviewed = None
            require(submitted["Turn"] == i and submitted["OperationKey"] == 0, "premature key")
            if submitted["Stage"] == "Admitted":
                require(len(events) > 1 and terminal["OperationKey"] > 0 and
                        terminal["OperationKey"] not in keys, "operation reused")
                keys.add(terminal["OperationKey"])
        origin = reviewed["FromTurn"] if reviewed else i
        start = ticks(first(parts[origin - 1])["At"])
        for j, e in enumerate(events):
            report = e["Latest"]
            require(now <= ticks(e["At"]) <= ticks(run["Now"]) and report["Turn"] == origin and
                    (not j or report["OperationKey"] == terminal["OperationKey"]) and
                    report["ActivityId"] == submitted["ActivityId"] and report["Action"] == submitted["Action"],
                    "foreign action")
            now = ticks(e["At"])
            if w := e.get("Watch"):
                require(j and report == events[j - 1]["Latest"], "watch changed handoff")
                check_watch(w, e, start, profile)
                counts["watch"] += 1
                if w["Turn"]:
                    require(w["Turn"] == i + 1 and e is end, "vote out of order")
                    pending = w
                else:
                    counts["local"] += 1
            elif j:
                require(e["Cause"] == "Handoff", "unexpected drive")
        now = ticks(run["Now"])
        if run["Stop"] == "Horizon":
            require(i == len(parts) and now == target and following["At"] > now and
                    following["Mode"] == "Observe", "unfinished horizon")
        else:
            require(run["Stop"] == "TurnLimit" and following["At"] == now <= target and
                    following["Mode"] == ("Reconsider" if pending else "Mind"), "wrong next step")
        economy = part["Economy"]
        paid = economy["Balance"] - balance
        require(paid >= 0 and economy["Balance"] + economy["Treasury"] == 10000, "funds")
        if terminal["Stage"] == "Completed":
            counts["completed"] += 1
        else:
            require(not paid and (not previous or previous["Economy"] == economy), "unearned payment or skill")
        if paid:
            job = next(job for job in data["Jobs"] if job["Id"] == economy["Recent"][-1]["Job"])
            level = next(x["Level"] for x in economy["Skills"] if x["Name"] == job["Skill"])
            require(terminal["Action"] == "engage" and paid == job["PayFen"] and
                    ticks(end["At"]) - start == max(1, job["WorkMinutes"] - level + job["Minimum"]) * MINUTE,
                    "unearned salary or inherited progress")
            ledger.append(dict(Number=len(ledger) + 1, Job=job["Id"], Fen=paid, At=ticks(end["At"])))
        require(economy["Recent"] == ledger, "receipt sequence")
        previous, balance = part, economy["Balance"]
    require(not pending and counts["watch"] == counts["local"] + counts["Continued"] + counts["Stopped"],
            "unconsumed vote")
    counts["turns"] = len(parts)
    return counts


def comparisons(records):
    for a, b, field, duration, index, prompt, stop in [
        ("offline-long", "offline-quick", "StudyMinutes", 32, 0, (True, False), (True, False)),
        ("deepseek-long", "deepseek-brief", "WorkMinutes", 40, 1, (True, False), (False, False)),
        ("deepseek-strain", "deepseek-strain-brief", "WorkMinutes", 40, 1, (True, True), (True, False)),
    ]:
        left, right = records[a], records[b]
        jobs = deepcopy(left["Jobs"])
        require(jobs[0][field] == duration, "long condition")
        jobs[0][field] = 3
        require(jobs == right["Jobs"] and all(left[k] == right[k] for k in
                ("Source", "Profile", "Initial", "Start", "Delivery", "Minutes")), "uncontrolled variation")
        x, y = left["Parts"], right["Parts"]
        u, v = [last(p[index])["Watch"] for p in (x, y)]
        require(u["At"] == v["At"] and u["Pulse"]["Effective"] == v["Pulse"]["Effective"] and
                u["Current"]["Phrase"] == v["Current"]["Phrase"] and u["Best"]["Other"] == v["Best"]["Other"] and
                u["Best"]["DelayCost"] > v["Best"]["DelayCost"] and u["Current"]["Net"] < v["Current"]["Net"] and
                (u["PreferSwitch"], v["PreferSwitch"]) == prompt and
                tuple(first(p[index + 1])["Latest"]["Stage"] == "Stopped" for p in (x, y)) == stop, "paired votes")
    p = records["deepseek-strain"]["Parts"]
    q = records["deepseek-strain-brief"]["Parts"]
    require(all(first(p[i])["Decision"]["Intention"] == first(q[i])["Decision"]["Intention"] for i in (0, 1))
            and p[3]["Revision"]["Plan"] == "Preserved" and p[3]["Purpose"]["Experience"] == []
            and first(p[4])["Latest"]["Action"] == "drink" and first(p[6])["Latest"]["Action"] == "rest"
            and p[18]["Valuation"]["Received"]["FromTurn"] == 14 and q[3]["Valuation"]["Received"]["FromTurn"] == 2,
            "unexpected restart or lost personal plan")
    asleep = records["offline-sleep"]["Parts"]
    require(last(asleep[0])["Latest"]["Stage"] == "Interrupted" and
            all(ticks(e["At"]) < ticks("09:02:00") for e in asleep[0]["Run"]["Events"] if e.get("Watch")) and
            first(asleep[1])["At"] == "09:32:00" and asleep[1]["Purpose"]["Update"]["Kind"] == "Failed",
            "unconscious vote or voluntary timeout")
    stalled = last(records["offline-blocked"]["Parts"][0])["Watch"]
    require(stalled["Cause"] == "Participation" and not stalled["Pulse"]["Engaged"] and
            stalled["Turn"] == 2, "stalled work")


def reject_changes(records, tmp):
    bad, output = tmp / "changed.json", tmp / "unexpected.json"

    def write(data):
        bad.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")

    for section, key in [
        (lambda p: last(p[0])["Watch"]["Pulse"], "Effective"),
        (lambda p: last(p[0])["Watch"]["Best"], "Advantage"),
        (lambda p: last(p[0])["Watch"], "FromTurn"),
        (lambda p: p[2]["Revision"], "ReviewTurn"),
        (lambda p: p[2]["Purpose"]["Update"], "Relief"),
        (lambda p: p[6]["Economy"], "Balance"),
    ]:
        doc = deepcopy(records["offline-long"])
        section(doc["Parts"])[key] += 1
        write(doc)
        execute("--replay", bad, error="与记录不同")
    execute("--resume", bad, "--rounds", 1, "--record", output, error="与记录不同")
    live = deepcopy(records["deepseek-strain"])
    live["Parts"][2]["Agent"]["Calls"][0]["Tools"][0]["Arguments"] = '{"choice":"continue"}'
    write(live)
    execute("--replay", bad, error="第 3 轮")
    require(not output.exists(), "invalid prefix accepted")


def check_inputs(tmp):
    output = tmp / "unexpected.json"
    profile = tmp / "profile.json"
    # 逐项命中旧版的数值边界和不支持该端口的版本，避免被新入口的模式检查提前拦下。
    for args in [(91, 0, 0), (0, 240, 0), (0, 0, -1), (0, 0, 10801)]:
        execute("--adaptive", "--start", *args, "--record", output, error="--start 仅用于在办感知")
    execute("--valuation", "--start", 0, 0, 1, "--record", output, error="--start 仅用于在办感知")
    for errors in (dict(ReviewMinutes=0), dict(SwitchCost=51), dict(Margin=-1),
                   dict(ReviewMinutes=1, QuietSeconds=61), dict(RetryMinutes=61)):
        data = load(BASE / "balanced.json")
        data["Engagement"].update(errors)
        profile.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
        execute("--profile", profile, "--record", output, error="角色倾向与实际感知端口不匹配")
    execute("--valuation", "--profile", BASE / "balanced.json", "--record", output, error="历史模式不一致")
    # 这组未传历史配置的旧入口原来使用第十一版身体，保留原条件以确认在办交接不能跳过。
    execute("--subjective", "--start", 89, 0, 1800, "--jobs", BASE / "long.json", "--rounds", 3, "--away", 1, 1,
            "--record", output, error="离开前必须已核对")
    require(not output.exists(), "invalid input created a recording")


def main():
    records, meters, online = {}, [], Counter()
    with TemporaryDirectory() as folder:
        tmp = Path(folder)
        for live, names in [(False, OFFLINE), (True, LIVE)]:
            for suffix in names:
                key = ("deepseek-" if live else "offline-") + suffix
                path = BASE / (key + ".json")
                data = records[key] = load(path)
                require(data["Source"] == ("DeepSeek" if live else "Offline"), "source")
                require("重演一致" in execute("--replay", path), "replay")
                meters.append(verify_usage(data))
                result = verify(data)
                if live:
                    jobs = LIVE[suffix]
                    online.update(result)
                    if jobs:
                        require(data["Profile"] == load(BASE / "balanced.json"), "live profile")
                else:
                    rounds, minutes, start, jobs = OFFLINE[suffix]
                    args = ["--adaptive", "--minutes", minutes]
                    if start:
                        args.extend(["--start", *start])
                    if jobs:
                        args.extend(["--jobs", BASE / (jobs + ".json")])
                    fresh = tmp / path.name
                    execute(*args, "--rounds", rounds, "--record", fresh)
                    require(load(fresh) == data, "offline result drift")
                    if suffix == "long":
                        prefix, joined = tmp / "prefix.json", tmp / "joined.json"
                        execute(*args, "--rounds", 1, "--record", prefix)
                        require(load(prefix)["Parts"][-1]["Run"]["Next"]["Mode"] == "Reconsider", "wrong cut")
                        execute("--resume", prefix, "--rounds", rounds - 1, "--record", joined)
                        require(data == load(joined), "divergence at pending review")
                if jobs:
                    require(data["Jobs"] == load(BASE / (jobs + ".json")), "job table")
                print(key, dict(result))
        comparisons(records)
        reject_changes(records, tmp)
        check_inputs(tmp)
    calls, prompt, completion, hit, miss = map(sum, zip(*meters))
    print(f"DeepSeek archived decisions {dict(online)}")
    print(f"Unique calls={calls} prompt={prompt} completion={completion} hit={hit} miss={miss} rate={hit/prompt:.2%}")
    print(f"PASS {len(records)} replays, {len(OFFLINE)} rebuilds, 3 paired comparisons, pending resume, "
          "7 forged records and 12 invalid inputs rejected.")


if __name__ == "__main__":
    main()
