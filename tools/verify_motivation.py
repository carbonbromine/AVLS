"""重建三种倾向的五条完整轨迹，独立核查主观状态、注意分配和实际业务交接。全程离线。"""
from copy import deepcopy
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_life_loop import DATA, execute, load, require, ticks, verify_parts

BASE = DATA / "motivation"
CHANGE = BASE / "connection.json"
LETTER = "晚点我想去河边散步。你有空吗？"


def verify_mental(data, *, answered=True):
    profile = data["Profile"]
    keys = {n["Key"]: n for n in profile["Needs"]}
    require(1 <= len(keys) == len(profile["Needs"]) <= 8, "number of needs")
    read = False
    operations = set()
    for part in data["Parts"]:
        events = part["Run"]["Events"]
        event = events[0]
        moment = part["Moment"]
        decision = event["Decision"]
        require((moment["At"], moment["Turn"]) == (ticks(event["At"]), decision["Turn"]), "time or turn")
        levels = moment["Needs"]
        require([n["Key"] for n in levels] == sorted(keys), "missing or duplicated pressure")
        for n in levels:
            require(all(0 <= n[k] <= 100 for k in ("Internal", "Felt", "Strength")), "pressure out of range")
            source = max(n["Felt"], n["Internal"])
            require(n["Strength"] == source * keys[n["Key"]]["Importance"] // 100, "weighted pressure")
        feeling = moment["Feeling"]
        require(0 <= feeling["Arousal"] <= 100 and abs(feeling["Valence"]) <= 100
                and abs(feeling["Control"]) <= 100, "affect out of range")
        chosen = moment["Selected"]
        require(1 <= moment["Width"] <= profile["Breadth"] <= 4 and len(chosen) <= moment["Width"], "width")
        require(len({(w["Source"], w["Topic"]) for w in chosen}) == len(chosen), "duplicate topic")
        for weight in chosen:
            require(weight["Priority"] in ("Urgent", "Clarify", "Overdue", "Normal"), "priority")
            require(0 <= weight["Interest"] <= 80 and 0 <= weight["Familiarity"] <= 40
                    and 0 <= weight["Continuity"] <= profile["Persistence"], "attention bounds")
        story = decision["Experience"]
        require(moment["Voice"] in story.splitlines(), "voice missing from real observation")
        for field in ("Lead", "Rival"):
            if moment[field]:
                require(keys[moment[field]]["Wish"] in moment["Voice"], "wrong wish")
        require(all(k not in story for k in (*keys, "Salience", "Internal", "Arousal", "OperationKey")), "leak")
        # 本段末的已读状态不能证明开窗前已经读信。只看前段的回执来检查正文边界。
        if not read:
            require(LETTER not in story and all(w["Topic"] != "letter" for w in chosen), "premature content")
        if not read and part["Message"]["Read"]:
            require(events[-1]["Latest"]["Stage"] == "Completed" and events[-1]["Latest"]["Action"] == "read",
                    "read without completion")
        read = part["Message"]["Read"]
        final = events[-1]["Latest"]
        if final["OperationKey"]:
            require(final["OperationKey"] not in operations, "operation was repeated")
            operations.add(final["OperationKey"])
        ledger = part["Economy"]
        require(ledger["Balance"] + ledger["Treasury"] == 10000, "money not conserved")
        require(sum(row["Fen"] for row in ledger["Recent"]) == ledger["Balance"], "early payment")
        require(all(row["At"] <= ticks(part["Run"]["Now"]) for row in ledger["Recent"]), "future payment")
    require(read or not data["Parts"][-1]["Message"]["Answer"], "reply before reading")
    if answered is not None:
        require(read and bool(data["Parts"][-1]["Message"]["Answer"]) == answered, "actual reply differs")


def verify_usage(data):
    calls = [call for p in data["Parts"] if p["Agent"] for call in p["Agent"]["Calls"]]
    for call in calls:
        m = call["Meter"]
        require(call["Channel"] in ("role", "dm") and m["Calls"] == m["Reported"] == 1, "unreported call")
        require(m["Hit"] + m["Miss"] == m["Prompt"] and m["Prompt"] + m["Completion"] == m["Total"], "usage")
    for channel, field in (("role", "Role"), ("dm", "Meaning")):
        for key, value in data[field].items():
            require(sum(c["Meter"][key] for c in calls if c["Channel"] == channel) == value, (field, key))
    require(bool(calls) == (data["Source"] == "DeepSeek"), "offline service usage")
    return [len(calls), *(sum(c["Meter"][key] for c in calls) for key in ("Prompt", "Completion", "Hit", "Miss"))]


def verify_pair(left, right, live):
    wanted = deepcopy(left["Profile"])
    need = next(n for n in wanted["Needs"] if n["Key"] == "connection")
    require(need["Initial"] == 62, "baseline setting")
    need["Initial"] = 98
    require(wanted == right["Profile"] == load(CHANGE), "more than one parameter changed")
    for key in ("Minutes", "Rounds", "Start", "Delivery"):
        require(left[key] == right[key], key)
    a, b = left["Parts"], right["Parts"]
    require(a[0]["Moment"]["Selected"] == b[0]["Moment"]["Selected"], "different initial evidence")
    require((a[0]["Moment"]["Lead"], b[0]["Moment"]["Lead"]) == ("security", "connection"), "lead")

    def alert(parts):
        return next(w["Interest"] for p in parts for w in p["Moment"]["Selected"] if w["Topic"] == "alert")

    require((alert(a), alert(b)) == (37, 59), "link effect")
    if live:
        require(len(a) == len(b) == 10, "record length")
        for parts in (a, b):
            require(parts[6]["Moment"]["Feeling"]["Arousal"] >= 55
                    and [p["Moment"]["Width"] for p in parts[6:8]] == [3, 2], "width time boundary")
        require(a[-1]["Economy"]["Balance"] == 0 and b[-1]["Economy"]["Balance"] == 1200, "final accounts")
        require(b[8]["Moment"]["Lead"] == "security" and b[7]["Moment"]["Lead"] == "connection", "after reply")
    else:
        # 探针输入相同的六次行动，直至第七轮才分叉。此时两者的外部事实仍逐项相同。
        for i in range(6):
            require(a[i]["Run"]["Events"][0]["Decision"]["Intention"] ==
                    b[i]["Run"]["Events"][0]["Decision"]["Intention"], "different prior decisions")
            require(all(a[i][k] == b[i][k] for k in ("Body", "World", "Economy", "Message")), "world drift")
        require([p[6]["Moment"]["Width"] for p in (a, b)] == [3, 2], "attention failed to diverge")
        require([p[6]["Run"]["Events"][0]["Latest"]["Stage"] for p in (a, b)] == ["Admitted", "Wait"],
                "unchanged observed options")
        require(a[-1]["World"]["Here"] == "home" and b[-1]["World"]["Here"] == "enroute", "false arrival")


def verify_narrow(reference):
    file = BASE / "deepseek-narrow.json"
    data = load(file)
    require(data["Protocol"] == 2 and data["Source"] == "DeepSeek", "wrong source")
    wanted = deepcopy(reference["Profile"])
    wanted["Breadth"] = 2
    require(wanted == data["Profile"] == load(BASE / "narrow.json"), "not a breadth-only change")
    require(all(data[k] == reference[k] for k in ("Minutes", "Rounds", "Start", "Delivery")), "start")
    require("自主运行重演一致" in execute("--replay", file), "narrow")
    completed = verify_parts(data)
    verify_mental(data, answered=False)
    meter = verify_usage(data)
    parts = data["Parts"]
    require(parts[0]["Moment"]["Selected"] == reference["Parts"][0]["Moment"]["Selected"][:2], "visible limit")
    # 本人能说出一个未在场的想法，不能因为说过就执行。核对后的真实效果仅为延期。
    events = [p["Run"]["Events"] for p in parts]
    require(len(parts) == 10 and completed == 4 and events[1][0]["Latest"]["Stage"] == "Deferred", "defer")
    require(events[0][0]["Decision"]["Interpretation"]["Meaning"]["Kind"] == "later", "interpretation")
    require(parts[0]["World"] == parts[1]["World"] == parts[2]["World"], "effect without authority")
    require(events[3][-1]["Latest"]["Action"] == "drink" and events[3][-1]["Latest"]["Stage"] == "Completed",
            "actual drink")
    require(events[-1][-1]["Latest"]["Action"] == "read" and parts[-1]["Run"]["Next"]["Cause"] == "Urgent",
            "letter not held for the next observation")
    print(f"deepseek-narrow turns={len(parts)} completed={completed} steps={sum(p['Run']['Steps'] for p in parts)}"
          f" stop={parts[-1]['Run']['Stop']} at={parts[-1]['Run']['Now']} recorded_calls={meter[0]}")
    return meter


def reject_changes(data, file):
    changes = [
        (("Profile", "Needs", 2, "Initial"), 98),
        (("Parts", 0, "Moment", "Feeling", "Valence"), 0),
        (("Parts", 1, "Moment", "Needs", 0, "Strength"), 0),
        (("Parts", 0, "Moment", "Lead"), "growth"),
        (("Parts", 0, "Moment", "Rival"), ""),
        (("Parts", 0, "Moment", "Selected", 0, "Priority"), "Urgent"),
        (("Parts", 0, "Moment", "Selected", 0, "Interest"), 99),
        (("Parts", 1, "Moment", "At"), 0),
        (("Parts", 0, "Moment", "Width"), 4),
        (("Parts", 2, "Moment", "Voice"), "伪造的感受。"),
    ]
    for path, value in changes:
        altered = deepcopy(data)
        node = altered
        for key in path[:-1]:
            node = node[key]
        require(node[path[-1]] != value, "mutation had no effect")
        node[path[-1]] = value
        file.write_text(json.dumps(altered, ensure_ascii=False), encoding="utf-8")
        execute("--replay", file, error="与记录不同")
    return len(changes)


def reject_profiles(file):
    raw = json.dumps(load(CHANGE), ensure_ascii=False)
    cases = [
        (raw.replace('"Initial": 98', '"Initial": 6, "Initial": 98'), "重复字段"),
        (raw.replace('"Reactivity": 75', '"Reactivity": 101'), "参数无效"),
        (raw.replace('"Option": "read"', '"Option": "fake"'), "端口不匹配"),
        (raw.replace('"Breadth"', '"Unknown"'), "JSON 结构或字段无效"),
        ('{"Needs":[],"Links":[]}', "至少一项"),
        (" " * 65537, "缺失或过大"),
    ]
    dest = file.with_name("invalid-result.json")
    for text, error in cases:
        require(text != raw, "profile mutation failed")
        file.write_text(text, encoding="utf-8")
        execute("--profile", file, "--record", dest, error=error)
        require(not dest.exists(), "saved invalid input")
    execute("--profile", CHANGE, "--baseline", error="--profile 不能与")
    execute("--profile", CHANGE, "--from-history", CHANGE, error="--profile 不能与")
    execute("--profile", error="缺少文件名")
    return len(cases) + 3


def main():
    meters = []
    with TemporaryDirectory() as folder:
        tmp = Path(folder)
        for live in (False, True):
            pair = []
            for changed in (False, True):
                tag = ("deepseek" if live else "offline") + ("-connection" if changed else "")
                file = BASE / (tag + ".json")
                data = load(file)
                require(data["Protocol"] == 2 and data["Source"] == ("DeepSeek" if live else "Offline"), tag)
                if not live:
                    fresh = tmp / file.name
                    execute("--motivation", *(["--profile", CHANGE] if changed else []), "--record", fresh)
                    require(load(fresh) == data, "fresh probe diverged")
                require("自主运行重演一致" in execute("--replay", file), tag)
                completed = verify_parts(data, allow_in_flight=changed and not live)
                verify_mental(data)
                meter = verify_usage(data)
                meters.append(meter)
                pair.append(data)
                print(f"{tag} turns={len(data['Parts'])} completed={completed} steps={sum(p['Run']['Steps'] for p in data['Parts'])}"
                      f" stop={data['Parts'][-1]['Run']['Stop']} at={data['Parts'][-1]['Run']['Now']} recorded_calls={meter[0]}")
            verify_pair(*pair, live)
            if live:
                meters.append(verify_narrow(pair[0]))
            else:
                altered = reject_changes(pair[0], tmp / "changed.json")
        invalid = reject_profiles(tmp / "invalid.json")
    calls, prompt, completion, hit, miss = map(sum, zip(*meters))
    print(f"Recorded calls={calls} prompt={prompt} completion={completion} total={prompt+completion}"
          f" hit={hit} miss={miss} hit_rate={100*hit/prompt:.2f}%")
    print(f"Rejected {altered} evidence mutations and {invalid} invalid profiles or modes.")
    print("Mind motivation, appraisal, attention and both paired replays passed offline. No online requests.")


if __name__ == "__main__":
    main()
