"""第十三阶段。按可见选项、实际决策与终态，从零重做取舍归因和各时间尺度的自我认识。全程离线。"""
from collections import Counter
from pathlib import Path
from copy import deepcopy
import json
import re
from tempfile import TemporaryDirectory

from verify_life_loop import DATA, execute, load, require, ticks
from verify_motivation import verify_usage
from verify_reflection import DAY, SECOND, decision, divide, verify as verify_reflection

BASE = DATA / "identity"


def axes(profile):
    values = profile["Identity"]["Values"]
    if values is None:
        values = [dict(Key=n["Key"], Anchor=0, Needs=[n["Key"]]) for n in profile["Needs"]]
    return sorted(values, key=lambda v: v["Key"])


def position(rule, value, anchor, history, now):
    """从完整终态历史重新分期。不读取前一帧的偏移、计数、时段或摘要。"""
    intervals = []
    for item in history:
        src = item["Origin"]
        other = src["Alternative"]
        if value is None:
            if src["Method"] is None:
                continue
            chose = not src["Choice"]["Known"]
        else:
            if not other or value not in (other["Value"], src["Choice"]["Value"]):
                continue
            chose = src["Choice"]["Value"] == value
        if not intervals or item["At"] - intervals[-1][0][0] >= DAY:
            intervals.append([])
        intervals[-1].append((item["At"], chose, (item["Change"] or 0) > 0, src["OperationKey"]))

    window, needed = DAY * rule["MemoryDays"], rule["AgreementDays"]
    core, change, batches = 0, None, []
    for batch in intervals:
        yes = [k for _, chose, good, k in batch if chose and good]
        no = [k for _, chose, good, k in batch if not chose and good]
        batches.append((batch[0][0], len(yes), len(no)))
        when = batch[0][0] + DAY
        evidence = batches[-needed:]
        if when > now or len(evidence) < needed or when - evidence[0][0] > window:
            continue
        direction = {int(a > b) - int(a < b) for _, a, b in evidence}
        if direction not in ({1}, {-1}):
            continue
        step = 3 if direction == {1} else -3
        if abs(core + step) > 12:
            continue
        change = dict(Since=evidence[0][0], At=when, Before=core, After=core + step,
                      Supported=sum(a for _, a, _ in evidence), Opposed=sum(b for _, _, b in evidence),
                      Example=(yes if step > 0 else no)[-1])
        core += step

    visible = [b for b in batches[-8:] if now - b[0] < window]
    trials = [row for batch in intervals[-8:] if now - batch[0][0] < window for row in batch]
    choices = sum(c for _, c, _, _ in trials)
    signs, eligible = [], 0
    for start, pos, neg in visible:
        freshness = (window - now + start) * 100 // window
        if freshness and pos + neg:
            signs.append(divide((pos - neg) * freshness, pos + neg))
            eligible += pos + neg
    recent = divide(6 * sum(signs), len(signs) * 100) if eligible >= 2 else 0
    weight = rule["Influence"]
    bias = anchor + divide((recent + core) * weight, 100)
    stable = anchor + divide(core * weight, 100)
    return dict(Value=value, Anchor=anchor, Core=core, Periods=len(visible), Chosen=choices,
                Passed=len(trials) - choices, Supported=sum(a for _, a, _ in visible),
                Opposed=sum(b for _, _, b in visible), Recent=recent, Applied=max(-24, min(24, bias)),
                Tension=recent * stable < 0, Shift=change)


def projected(profile, history, now):
    rule = profile["Identity"]
    return [position(rule, v["Key"], v["Anchor"], history, now) for v in axes(profile)] + [
        position(rule, None, rule["Curiosity"], history, now)]


def check_options(record, part):
    """核对压力取自当时原始需要。样例中的具体做法全程维持同名，改名、歧义和多目的另由插件测试覆盖。"""
    profile = record["Profile"]
    event, used = decision(part), part["Identity"]["Last"]
    reply = event["Decision"]
    require((used["At"], used["Turn"], used["Watching"]) ==
            (ticks(event["At"]), reply["Turn"], event["Cause"] == "Reconsider"), "wrong self window")
    if used["Guarded"] or profile["Identity"]["Influence"] == 0:
        require(not used["Voice"], "claimed an influence when guarded or observing")
    require(used["Voice"] in reply["Experience"], "voice absent from actual role input")
    for token in ("IdentityShift", "OperationKey", "Supported", "Opposed", "Pressure", "FromTurn", "Tension"):
        require(token not in reply["Experience"] and token not in json.dumps(reply["Interpretation"]), "private axis")
    if used["Watching"] or used["Guarded"]:
        require(not used["Options"], "no free comparison here")
    if used["Watching"]:
        return
    require(used["Voice"] in part["Purpose"]["Voice"], "self not available to plan")
    needs = {n["Key"]: n for n in part["Moment"]["Needs"]}
    intense = part["Moment"]["Feeling"]["Arousal"] >= 55 or any(n["Felt"] >= 80 for n in needs.values())
    require(intense == used["Guarded"], "acute feelings not respected")
    owned = {n: v["Key"] for v in axes(profile) for n in v["Needs"]}
    opportunities = used["Options"]
    require(len(set(o["Phrase"] for o in opportunities)) == len(opportunities), "ambiguous action")
    for o in opportunities:
        key = o["Need"]
        need = needs[key]
        strength = max(need["Internal"], need["Felt"]) * next(
            n["Importance"] for n in profile["Needs"] if n["Key"] == key) // 100
        candidates = [l for l in profile["Links"] if l["Option"] and l["Need"] == key]
        require(o["Phrase"] in reply["Experience"] and o["Value"] == owned[key] and
                need["Strength"] == strength and o["Pressure"] >= 20 and
                o["Pressure"] in [strength * l["Relevance"] // 100 for l in candidates], "inflated alternative")
        skills = part["Purpose"]["Experience"]
        require(o["Known"] == any(s["Phrase"] == o["Phrase"] for s in skills), "fictional familiarity")
        for q in part.get("Valuation", {}).get("Choices", []):
            if q["Phrase"] == o["Phrase"]:
                require(any(r["Need"] == key and r["State"] == "Short" for r in part["Valuation"]["Readings"]),
                        "non-actionable amount")


def bind(parts, launch, key):
    """从实际选择或独立解释的选项序号找原提议，确认时不能用新的在场机会补证。"""
    launched = parts[launch - 1]
    proposal = launch - int(decision(launched)["Decision"]["Verifying"])
    original = parts[proposal - 1]
    req = decision(original)
    reply, frame = req["Decision"], original["Identity"]["Last"]
    if proposal != launch:
        require(req["Latest"]["Stage"] == "Proposed", "confirmed a choice with no proposal")
    if frame["Guarded"] or launched["Identity"]["Last"]["Guarded"]:
        return None
    if reply["Interpretation"]:
        meaning = reply["Interpretation"]["Meaning"]
        pick = meaning["Sequence"]["First"] if meaning["Sequence"] else meaning["Pick"]
        require(pick > 0 and (meaning["Sequence"] or meaning["Kind"] == "now"), "no immediate choice")
        phrase = reply["Interpretation"]["Input"]["Options"][pick - 1]["Phrase"]
    else:
        phrase = reply["Intention"].split("「")[0]
    options = frame["Options"]
    chosen = next((x for x in options if x["Phrase"] == phrase), None)
    if not chosen:
        return None
    rivals = [o for o in options if o["Value"] != chosen["Value"] and chosen["Pressure"] - o["Pressure"] <= 25]
    same = [o for o in options if o["Need"] == chosen["Need"] and o["Known"] != chosen["Known"]
            and chosen["Pressure"] - o["Pressure"] <= 25]
    rival = max(rivals, key=lambda x: x["Pressure"], default=None)
    if rival and len({o["Value"] for o in rivals if o["Pressure"] == rival["Pressure"]}) > 1:
        rival = None
    method = max(same, key=lambda x: x["Pressure"], default=None)
    if not rival and not method:
        return None
    return dict(Turn=proposal, At=ticks(req["At"]), FromTurn=launch, OperationKey=key,
                Choice=chosen, Alternative=rival, Method=method)


def benefit(record, part, origin, at):
    key = origin["Choice"]["Need"]
    criterion = next((c for c in record["Profile"]["Criteria"] if c["Need"] == key), None)
    if criterion:
        # 本组可计量凭据为本人账本。核实真正的入账，再按目标裁剪，不能把预估或外部变动当作效果。
        receipt, = [row for row in part["Economy"]["Recent"] if row["At"] == at]
        balance = part["Economy"]["Balance"]
        target = criterion["Target"]
        delta = max(0, target - balance + receipt["Fen"]) - max(0, target - balance)
        return ("Progress" if delta > 0 else "NotAdvanced"), delta
    launch = record["Parts"][origin["FromTurn"] - 1]
    level, = [n["Internal"] for n in launch["Moment"]["Needs"] if n["Key"] == key]
    first = record["Parts"][origin["Turn"] - 1]["Moment"]
    strength, = [n["Strength"] for n in first["Needs"] if n["Key"] == key]
    surfaces = {(s["Source"], s["Topic"]) for s in first["Selected"]}
    link, = [l for l in record["Profile"]["Links"] if l["Option"] and l["Need"] == key and
             (l["Source"], l["Topic"]) in surfaces and
             strength * l["Relevance"] // 100 == origin["Choice"]["Pressure"]]
    if not link["Relief"]:
        return "Unverified", None
    require(level >= link["Relief"] > 0, "insufficient internal pressure to establish relief")
    return "Relieved", link["Relief"]


def verify(record, protocol=9):
    verify_reflection(record, protocol=protocol)
    profile = record["Profile"]
    parts = record["Parts"]
    gaps = ([record["Away"]] if "Away" in record else []) + record.get("MoreAway", [])
    after = [g["After"] for g in gaps]
    require(after == sorted(set(after)) and all(0 < i < len(parts) for i in after), "wrong absence order")
    target = ticks(record["Start"]) + DAY * record["Minutes"] // 1440
    history, origins, stats = [], {}, Counter()
    active, held = None, {}
    for turn, part in enumerate(parts, 1):
        run, view = part["Run"], part["Identity"]
        end, prior = ticks(run["Now"]), view["Last"]
        if turn - 1 in after:
            previous = parts[turn - 2]["Run"]
            duration = gaps[after.index(turn - 1)]["Hours"]
            require(previous["Next"]["Mode"] == "Mind" and 1 <= duration <= 720, "unsettled before absence")
            target += duration * DAY // 24
            require(prior["At"] >= ticks(previous["Now"]) + duration * DAY // 24, "short absence")
        require(ticks(run["Target"]) == target and view["At"] == end, "changed elapsed time")
        check_options(record, part)
        expected = projected(profile, history, prior["At"])
        require(prior["Positions"] == expected, (turn, "personal judgment used the future"))
        stats["voice"] += bool(prior["Voice"])
        stats["guard"] += prior["Guarded"]
        stats["tension"] += any(x["Tension"] for x in expected)
        for e in run["Events"]:
            last = e["Latest"]
            stage, k = last["Stage"], last["OperationKey"]
            if stage in ("Running", "Accepted", "Completed") and k not in origins:
                require(k > 0 and not active and last["Turn"] == turn and
                        decision(part)["Latest"]["Stage"] == "Admitted", "no real launch")
                origins[k] = bind(parts, turn, k)
                active = k
            if stage == "Paused" and e.get("Decision"):
                require(k == active, "wrong pause")
                held[k] = active
                active = None
            if stage == "Resumed" and e.get("Decision"):
                require(not active, "already active")
                active = held.pop(k)
            if stage in ("Completed", "Stopped"):
                require(active == k, "wrong terminal key")
                active = None
                if stage == "Stopped" or not origins[k]:
                    continue
                origin = origins[k]
                when = ticks(e["At"])
                basis, amount = benefit(record, part, origin, when)
                history.append(dict(Origin=origin, At=when, Basis=basis, Change=amount))
                stats[basis] += 1
                stats["confirmed"] += origin["FromTurn"] != origin["Turn"]
                stats["methods"] += bool(origin["Method"])
        require(view["Current"] == origins.get(active), (turn, "wrong initial opportunity"))
        limit = end - profile["Identity"]["MemoryDays"] * DAY
        require(view["Recent"] == [x for x in history if x["At"] > limit][-6:], (turn, "wrong evidence"))
        require(view["Positions"] == projected(profile, history, end), (turn, "post-outcome drift"))
    require(not active and not held, "unfinished work in fixture")
    return stats


def config(stem):
    return BASE / f"{stem}.input.json"


def setup(profile):
    return ("--minutes", 115, "--start", 0, 0, 10800, "--jobs", config("studio"), "--profile", config(profile))


DAYS = ("--away", 3, 27, "--away", 8, 27)
OFFLINE = {"default": ("--identity", "--minutes", 60), "choices": setup("choices") + DAYS, "control": setup("control") + DAYS,
           "absence": setup("choices") + ("--away", 3, 27, "--away", 8, 216), "busy": setup("choices")}
LIVE = {"live-default": 12, "live-evolving": 29, "live-observe": 29}


def axis(part, key, before=False):
    view = part["Identity"]
    positions = view["Last"]["Positions"] if before else view["Positions"]
    return next(x for x in positions if x["Value"] == key)


def compare(records):
    baseline = records["default"]
    ordinary = records["live-default"]
    require(ordinary["Profile"] == baseline["Profile"] and ordinary["Jobs"] == baseline["Jobs"] and
            ordinary["Initial"] == baseline["Initial"] and ordinary["Minutes"] == 35, "wrong default")
    drink = ordinary["Parts"][1]
    require(drink["Body"]["Dry"] == drink["Identity"]["At"] - drink["Identity"]["Recent"][0]["At"] and
            drink["Identity"]["Recent"][0]["Basis"] == "Unverified" and
            axis(drink, "comfort")["Supported"] == 0, "a bodily event invented a durable value")
    for name in ("choices", "control", "busy", "absence", "live-evolving", "live-observe"):
        record = records[name]
        p = "control" if name in ("control", "live-observe") else "choices"
        require(record["Profile"] == load(config(p)) and record["Jobs"] == load(config("studio")) and
                record["Projects"] == baseline["Projects"] and record["Minutes"] == 115 and
                record["Initial"] == dict(DryMinutes=0, AwakeMinutes=0, DeliveryTicks=10800 * SECOND),
                (name, "different conditions"))
    profile = load(config("choices"))
    profile["Identity"]["Influence"] = 0
    require(profile == load(config("control")), "control differed in more than influence")

    # 固定同一条行动序列和原始压力，消除在线自由生成的差异，再比较学来的影响。
    x, y = (records[k]["Parts"] for k in ("choices", "control"))
    for a, b in zip(x, y):
        require(a["Identity"]["Recent"] == b["Identity"]["Recent"] and a["Economy"] == b["Economy"] and
                a["Body"] == b["Body"] and a.get("Moment", {}).get("Needs") == b.get("Moment", {}).get("Needs")
                and decision(a)["Decision"]["Intention"] == decision(b)["Decision"]["Intention"],
                "offline pair did not have the same history")
    require(x[:5] == y[:5] and x[5]["Purpose"] == y[5]["Purpose"], "influenced earlier decision")
    for i in (6, 7):
        score = {g["Need"]: g["Score"] for g in x[i]["Purpose"]["Goals"]}
        base = {g["Need"]: g["Score"] for g in y[i]["Purpose"]["Goals"]}
        require((score["growth"] - base["growth"], score["security"] - base["security"]) == (5, -5),
                "wrong amount of gradual transfer")
    require(x[8]["Identity"]["Last"]["Guarded"] and x[8]["Purpose"] == y[8]["Purpose"], "guard failed")
    absent = records["absence"]["Parts"]
    require(absent[:8] == x[:8] and not absent[8]["Identity"]["Recent"] and
            axis(absent[8], "mastery")["Shift"] == axis(x[8], "mastery")["Shift"] and
            axis(absent[8], "mastery")["Core"] == 3, "absence created or erased evidence")
    frequent = records["busy"]["Parts"][-1]["Identity"]
    require(len(frequent["Recent"]) == 4 and all(not a["Core"] for a in frequent["Positions"]),
            "one day of practice established a durable trait")

    for name in ("live-evolving", "live-observe"):
        data = records[name]
        require([data["Away"], *data["MoreAway"]] ==
                [dict(After=i, Hours=h) for i, h in ((6, 27), (15, 27), (21, 216))], "live schedule")
    working, watching = (records[k]["Parts"] for k in ("live-evolving", "live-observe"))
    # 两个角色走了同样一次补正，各自提交一个合法选择。驱动不得悄悄丢弃有矛盾的参数。
    for branch, mode in ((working, "keep"), (watching, "start")):
        role = [r for r in branch[21]["Agent"]["Calls"] if r["Channel"] == "role"]
        require([r["Choice"] for r in role] == ["arrange", "arrange", "none"], "unexpected correction budget")
        first, last = [json.loads(r["Tools"][0]["Arguments"]) for r in role[:2]]
        require(first["edit"] == "start" and first["goal"] and not first["steps"] and
                last["edit"] == mode and bool(last["goal"]) == (mode == "start") and not last["steps"],
                "edited an earlier response")
    require(working[0]["Purpose"]["Focus"] == "growth" and
            axis(working[3], "independence")["Supported"] == 1 and
            axis(working[5], "independence")["Tension"], "did not distinguish choice and recommendation")
    require([axis(working[i], "independence")["Core"] for i in (5, 14, 15, 20, 21)] == [0, 0, 3, 3, 6] and
            not working[21]["Identity"]["Recent"] and axis(working[21], None)["Core"] == -6 and
            axis(working[27], "independence", True)["Applied"] == 3, "lost acquired preference")
    require(working[27]["Identity"]["Last"]["Voice"] and working[27]["Purpose"]["Focus"] == "security" and
            watching[27]["Purpose"]["Focus"] == "growth" and axis(watching[27], None)["Core"] == -3 and
            all(s["Anchor"] == s["Applied"] for p in watching for s in p["Identity"]["Positions"]),
            "private observation changed decisions")
    require([p[-1]["Economy"]["Balance"] for p in (working, watching)] == [3900, 1950],
            "wrong end state for the recorded trajectories")


def variants(records, tmp):
    # 用三次运行产生同一份档案。未来的离开可以追加，前两次生成的字段和原决定不能被覆盖。
    source = records["choices"]
    args = setup("choices")
    for end, count in ((3, 3), (8, 5), (12, 4)):
        path = tmp / f"continue-{end}.json"
        execute(*args, "--rounds", count, "--record", path)
        data = load(path)
        require(data["Parts"] == source["Parts"][:end], "continuation changed its prefix")
        args = ("--resume", path, "--away", end, 27)
    require(data == source, "different resulting evidence after splitting")

    # 换职业的显示语言，不改变资格、对象、报价与因果键。
    jobs = load(config("studio"))
    names = ["标本核验", "字卡对读"]
    renamed = [dict(j, Title=n) for j, n in zip(jobs, names)]
    output, path = tmp / "renamed.json", tmp / "jobs.json"
    path.write_text(json.dumps(renamed), encoding="utf-8")
    args = [path if x == config("studio") else x for x in OFFLINE["choices"]]
    execute(*args, "--rounds", 12, "--record", output)
    raw = output.read_text(encoding="utf-8")
    for j, n in zip(jobs, names):
        raw = raw.replace(n, j["Title"])
    require(json.loads(raw) == source, "depended on display wording")

    # 旧档不注入任何新字段。在相同的第八版输入中仅启用无初始偏好、零采纳的投影。
    legacy = load(DATA / "reflection/default.json")
    config_file, passive = tmp / "passive.json", tmp / "witness.json"
    profile = deepcopy(records["default"]["Profile"])
    require(profile["Identity"]["Values"] is None, "preset conclusions in default")
    profile["Identity"]["Influence"] = 0
    config_file.write_text(json.dumps(profile), encoding="utf-8")
    execute("--profile", config_file, "--minutes", legacy["Minutes"], "--rounds", 12, "--record", passive)
    witness = load(passive)
    for p in witness["Parts"]:
        del p["Identity"]
    require(witness["Parts"] == legacy["Parts"][:12], "zero gain changed the eighth protocol")


def reject(records, tmp):
    path, sink = tmp / "bad.json", tmp / "unaccepted.json"

    def write(data):
        path.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")

    # 强制空实例重建，不能从旧档导入推测、长期结论或原选择。
    for field in ("origin", "alternative", "opportunity", "judgment", "core", "example", "protocol", "absent"):
        data = deepcopy(records["choices"])
        parts = data["Parts"]
        expected = "与记录不同"
        if field == "origin":
            parts[0]["Identity"]["Current"]["FromTurn"] += 1
        elif field == "alternative":
            parts[2]["Identity"]["Recent"][0]["Origin"]["Alternative"] = None
        elif field == "opportunity":
            parts[5]["Identity"]["Last"]["Options"][0]["Known"] ^= True
        elif field == "judgment":
            parts[6]["Identity"]["Last"]["Positions"][0]["Applied"] += 1
        elif field == "core":
            parts[8]["Identity"]["Positions"][0]["Core"] -= 1
        elif field == "example":
            parts[8]["Identity"]["Positions"][0]["Shift"]["Example"] += 1
        else:
            expected = "协议、来源或分段无效"
            if field == "protocol":
                data["Protocol"] = 8
            else:
                del parts[-1]["Identity"]
        write(data)
        execute("--replay", path, error=expected)
    data = deepcopy(records["choices"])
    data["Parts"][-1]["Identity"]["Positions"][0]["Core"] += 1
    write(data)
    execute("--resume", path, "--away", 12, 27, "--rounds", 1, "--record", sink, error="与记录不同")
    execute("--resume", BASE / "choices.json", "--away", 9, 1, "--record", sink, error="只能追加")
    execute(*setup("choices"), "--rounds", 3, "--away", 1, 1, "--record", sink, error="离开前必须")
    execute(*setup("choices"), "--rounds", 5, "--away", 3, 1, "--away", 3, 1, "--record", sink, error="依次离开")
    execute("--reflection", "--rounds", 12, *DAYS, "--record", sink, error="不能重复")
    execute("--reflection", *setup("choices"), "--record", sink, error="只接受第八版")
    for field, value in (("AgreementDays", 1), ("MemoryDays", 2), ("Influence", 101), ("Curiosity", -13)):
        profile = load(config("choices"))
        profile["Identity"][field] = value
        write(profile)
        execute("--profile", path, "--record", sink, error="参数无效")
    profile = load(config("choices"))
    del profile["Reflection"]
    write(profile)
    execute("--profile", path, "--record", sink, error="需要反思配置")
    require(not sink.exists(), "rejected run created a record")


def totals(meters):
    valid = list(map(sum, zip(*meters)))
    require(valid == [149, 423719, 6454, 354304, 69415], "accepted usage mismatch")
    # 前九轮、前二十一轮在当前档案里各计一次。换用修订后的主观表达及参数补正后只另计作废尾段。
    old = load(BASE / "superseded.json")
    require([(x["Reused"], x["From"], x["To"]) for x in old] == [(9, 10, 29), (21, 22, 29)],
            "charged a reused prefix")
    for run in old:
        for field in ("Role", "Meaning"):
            d = run[field]
            require(d["Calls"] == d["Reported"] and d["Hit"] + d["Miss"] == d["Prompt"] and
                    d["Total"] == d["Prompt"] + d["Completion"], "superseded usage mismatch")
            meters.append([d[k] for k in ("Calls", "Prompt", "Completion", "Hit", "Miss")])
    require(list(map(sum, zip(*meters))) == [218, 649707, 10084, 550784, 98923], "wrong old segment totals")
    for name in ("invalid-reply", "invalid-reply-2", "invalid-reply-3"):
        failed = (BASE / f"{name}.txt").read_text(encoding="utf-8")
        require("第 22 轮" in failed and "Incomplete InvalidReply" in failed and "edit=keep" in failed and
                "goal=文本(6)" in failed and "明细 2/2 次" in failed, "wrong rejected plan")
        rows = re.findall(r"输入 (\d+)，输出 (\d+)，缓存命中 (\d+)，未命中 (\d+).*?有明细 (\d+)/(\d+) 次", failed)
        require(len(rows) == 2, "missing rejected attempt")
        for prompt, output, hit, miss, count, reported in rows:
            require(count == reported and int(prompt) == int(hit) + int(miss), "rejected usage mismatch")
            meters.append(list(map(int, (count, prompt, output, hit, miss))))
    all_calls = list(map(sum, zip(*meters)))
    require(all_calls == [224, 658836, 10744, 558336, 100500], "total usage mismatch")
    print("accepted", valid, "including prior versions and incomplete", all_calls)


def main():
    records, meters = {}, []
    with TemporaryDirectory() as folder:
        tmp = Path(folder)
        for name in (*OFFLINE, *LIVE):
            path = BASE / f"{name}.json"
            record = records[name] = load(path)
            stats = verify(record)
            require(record["Rounds"] == len(record["Parts"]) == LIVE.get(name, 12) and
                    record["Parts"][-1]["Run"]["Stop"] == "TurnLimit", "wrong observation budget")
            report = execute("--replay", path)
            require("重演一致" in report and "选择前取向" in report, "record did not replay")
            require(record["Source"] == ("DeepSeek" if name in LIVE else "Offline"), "wrong model source")
            if name in OFFLINE:
                output = tmp / f"{name}.json"
                execute(*OFFLINE[name], "--rounds", 12, "--record", output)
                require(load(output) == record, (name, "offline rebuild diverged"))
            meters.append(verify_usage(record))
            print(name, dict(stats))
        compare(records)
        totals(meters)
        variants(records, tmp)
        reject(records, tmp)
    print("Identity verified. All requests were replayed offline.")


if __name__ == "__main__":
    main()
