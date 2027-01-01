"""离线重建协议十二，并用独立的库存、可达性和身体账核对每段实际发生的变化。"""
from collections import Counter
from copy import deepcopy
import json
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from verify_life_loop import load, ticks
from verify_mind import APP, DATA, ROOT, require

BASE = DATA / "habitat"
MAP = ROOT / "samples/Avls.MindLab/Environments/highland.json"
MINUTE = 600_000_000
HOUR = 60 * MINUTE


def run(*args, error=None):
    env = os.environ.copy()
    env.pop("DEEPSEEK_API_KEY", None)
    result = subprocess.run(["dotnet", str(APP), "--life", *map(str, args)], cwd=ROOT, env=env,
                            capture_output=True, encoding="utf-8", timeout=120)
    require(result.returncode == int(error is not None), (args, result.stderr[-400:]))
    if error:
        require(error in result.stderr and "重演一致" not in result.stdout, (args, error))
    elif "--replay" in args:
        require("重演一致" in result.stdout, (args, "没有完整重演"))


def index(rows):
    by_id = {row["Id"]: row for row in rows}
    require(len(rows) == len(by_id), "重复编号")
    return by_id


def check_body(body, before, elapsed, grams, awake, where):
    # 只用段末可核查的储备与负重重算，不采信模拟器给出的执行能力。
    state, capacity = body["State"], body["Capacity"]
    loss = (30 if state["Water"] < 200 * MINUTE else 0) + (25 if state["Energy"] < 180 * MINUTE else 0)
    loss += sum(15 for x in (650, 850) if state["Pressure"] >= x * MINUTE)
    loss += sum(10 for x in (120, 300) if state["Strain"] >= x * MINUTE)
    points = max(20, 100 - loss - 5 * min(4, grams // 1000)) if awake else 0
    require(all(capacity[k] == awake for k in ("Left", "Right", "Screen", "Awake")) and
            capacity["Points"] == points and 0 <= body["Workload"] <= (points + 20 if awake else 0),
            where + " 能力与真实负担不符")
    # 允许区间内有多个速率变化。消化累计不能超过历时上限，储备不能凭空增长。
    for key, rate, peak in (("Water", 12, 10), ("Energy", 8, 8)):
        pending, taken = "Pending" + key, "Ingested" + key
        absorbed = before.get(pending, 0) + (state[taken] - before.get(taken, 0)) * MINUTE - state[pending]
        require(0 <= absorbed <= rate * elapsed and
                before[key] - peak * elapsed <= state[key] <= before[key] + absorbed,
                (where, key, "吸收量或消耗速度与经过时间不符"))


def audit(record):
    env = record["Environment"]
    world = env["World"]
    places, goods = map(index, (world["Places"], world["Goods"]))
    start = ticks(record["Start"])
    here = world["Start"]
    live = record["Source"] == "DeepSeek"
    require(record["Protocol"] == 12 and record["Thinking"] is False and
            record["Source"] in {"DeepSeek", "Offline"} and "Profile" not in record and
            start == env["StartHour"] * HOUR, "非公开第十二版档案")
    previous = {k: dict(Location=g["Site"], Left=g["Count"], Added=0, Used=0, Lost=0,
                        Discarded=0, Found=not g["Hidden"]) for k, g in goods.items()}
    seen, actions, checked, calls = set(), Counter(), set(), {"role": Counter(), "dm": Counter()}
    last = start
    last_body = {k: env["Body"][k] * MINUTE for k in ("Water", "Energy")}
    frames = [*record["Parts"]]
    if "End" in record:
        frames.append(record["End"])
    for n, part in enumerate(frames, 1):
        where = f"第 {n} 段"
        run_data = part["Run"]
        now = ticks(run_data["Now"])
        space, body = part["Habitat"], part["Physiology"]
        capacity, state = body["Capacity"], body["State"]
        stocks = index(space["Stocks"])
        require(stocks.keys() == goods.keys() and space["Started"] == start and now >= last, where + " 时间或批次")
        if part is record.get("End"):
            require(run_data["Turns"] == 0 and run_data["Stop"] == "Horizon" and
                    not run_data["Events"] and "Agent" not in part, where + " 空窗不能补造决定")
        else:
            opening, = [e for e in run_data["Events"] if e.get("Decision")]
            require(opening["Decision"]["Turn"] == n and opening["Decision"]["Status"] == "Committed" and
                    run_data["Turns"] == 1 and bool(part["Agent"]) == live, where + " 决定不一致")
            if live:
                for call in part["Agent"]["Calls"]:
                    calls[call["Channel"]].update(call["Meter"])
            # 只按开窗之前的实际所在地核查。段末才搜到的物件不能出现在段首的即刻线索里。
            for focus in (part.get("Moment") or {}).get("Selected", []):
                if focus["Source"] == "world" and focus["Topic"].startswith("item_"):
                    item = previous[focus["Topic"][5:]]
                    require(item["Found"] and item["Location"] in {here, "bag"}, where + " 远方或隐藏物件泄露")

        receipts = Counter()
        for event in run_data["Events"]:
            latest = event["Latest"]
            if latest["Stage"] == "Completed":
                key = latest["OperationKey"]
                require(key > 0 and key not in checked, where + " 重复结算")
                checked.add(key)
                receipts[latest["Action"]] += 1
        actions.update(receipts)
        location = part["World"]["Here"]
        hour = now // HOUR % 24
        day = world["Dawn"] <= hour < world["Dusk"]
        local = places.get(location)
        require((local or location == "enroute") and location == capacity["Location"] and
                day == space["Daylight"] and space["Quiet"] == bool(local and local["Quiet"]) and
                space["Climate"] == (local["Day" if day else "Night"] if local else 0), where + " 位置或昼夜错误")
        searched = set(space["Searched"])
        require(seen <= searched <= places.keys() and len(searched - seen) == receipts["survey"] and
                searched - seen <= {location}, where + " 未查看便发现")
        mass = water = energy = 0
        changes = Counter()
        for key, g in goods.items():
            prior, row = previous[key], stocks[key]
            address = row["Location"]
            remaining, used, lost, added, discarded = (row[f] for f in ("Left", "Used", "Lost", "Added", "Discarded"))
            require(0 <= remaining <= g["Count"] and lost >= 0 and used >= prior["Used"] and
                    added >= prior["Added"] and discarded >= prior["Discarded"] and
                    lost + discarded >= prior["Lost"] + prior["Discarded"] and
                    g["Count"] + added == remaining + used + lost + discarded, (where, key, "份数不守恒"))
            require((address == "bag" or address in places) and (g["Portable"] or address == g["Site"]) and
                    row["Found"] == (not g["Hidden"] or g["Site"] in searched), (where, key, "归属或发现错误"))
            expired = 0 < g["LifeMinutes"] * MINUTE <= now - start
            require((not expired or remaining == 0) and (expired or lost + discarded == 0), (where, key, "寿命错误"))
            require(added == 0 or 0 < g["RefillMinutes"] * MINUTE * added <= now - start, (where, key, "补给超额"))
            if address != prior["Location"]:
                require({address, prior["Location"]} == {"bag", location}, (where, key, "隔空移动"))
                changes["carry" if address == "bag" else "store"] += 1
            if used > prior["Used"]:
                require(row["Found"] and address in {"bag", location}, (where, key, "隔空摄入"))
                changes["consume"] += used - prior["Used"]
            if discarded > prior["Discarded"]:
                changes["discard"] += 1
            mass += g["Grams"] * (remaining + lost) if address == "bag" else 0
            water += used * g["Water"]
            energy += used * g["Energy"]
        for key in ("carry", "store", "consume", "discard"):
            require(changes[key] == receipts[key], (where, key, "缺少对应完成回执"))
        require(mass == space["Grams"] <= world["BagGrams"] and
                (water, energy) == (state["IngestedWater"], state["IngestedEnergy"]), where + " 重量或成分不符")
        require(all(0 <= state[k] <= 1000 * MINUTE for k in ("Water", "Energy", "Pressure", "Strain")) and
                0 <= state["PendingWater"] <= water * MINUTE and 0 <= state["PendingEnergy"] <= energy * MINUTE,
                where + " 储备或吸收越界")
        awake = part["Body"]["SleepLeft"] == 0
        pending = state["PendingWater"] + state["PendingEnergy"]
        require(capacity["Swallow"] == (awake and pending <= 450 * MINUTE) and
                pending <= 900 * MINUTE, where + " 吞咽或消化异常")
        check_body(body, last_body, now - last, mass, awake, where)
        last_body = state
        seen, previous, here, last = searched, stocks, location, now
    if live:
        for channel, name in (("role", "Role"), ("dm", "Meaning")):
            require(dict(calls[channel]) == record[name], name + " 服务用量不符")
    return actions


def negative_cases(folder, first, sleeping):
    bad, output = folder / "changed.json", folder / "invalid-resume.json"

    def save(value):
        bad.write_text(json.dumps(value, ensure_ascii=False), encoding="utf-8")

    for field in ("Habitat", "Physiology"):
        changed = deepcopy(first)
        row = changed["Parts"][0][field]
        if field == "Habitat":
            row["Stocks"][0]["Left"] += 1
        else:
            row["State"]["IngestedWater"] += 1
        save(changed)
        run("--replay", bad, error="与记录不同")
        run("--resume", bad, "--rounds", 1, "--record", output, error="与记录不同")
        require(not output.exists(), "伪造前缀被续写")
    changed = deepcopy(sleeping)
    changed["End"]["Body"]["SleepLeft"] += 1
    save(changed)
    run("--replay", bad, error="与记录不同")
    save({"Bad": True})
    run("--environment", bad, error="环境表的 JSON")
    bad.write_text('{"World":{"Start":"x","Start":"y"}}', encoding="utf-8")
    run("--environment", bad, error="重复字段")
    save({**first["Environment"], "StartHour": 25})
    run("--environment", bad, error="参数无效")
    run("--environment", MAP, "--subjective", error="不能与其他模式混用")
    run("--minutes", 1441, error="时长或轮数不合法")
    run("--start", 30, 40, 5, error="请用 --environment")
    # 正在处理的行动必须经过本人复核，禁止用新版离开入口跳过它。
    run("--environment", MAP, "--rounds", 2, "--away", 1, 1, "--record", output, error="离开前必须已核对")
    require(not output.exists(), "在办期间擅自离开")


def check_sizes(folder):
    # 两端都用同一套入口。配置只改变物理条件和公开说法，不预选某个行为。
    places = [dict(Id=f"p{i:031}", Name=f"第{i}处", Day=2, Night=-2, Quiet=False) for i in range(32)]
    start = places[0]["Id"]
    links = [dict(Origin=start, Destination=p["Id"], Phrase="前往" + p["Name"], Minutes=1440)
             for p in places[1:5]]
    goods = [dict(Id=f"c{i:031}", Site=start, Name=f"第{i}批", Count=100, Grams=50000,
                  Energy=400, Water=50, Use=f"尝一份第{i}批", Seconds=3600, LifeMinutes=525600)
             for i in range(12)]
    for name, sites, stock, routes in (("empty", places[:1], [], []), ("full", places, goods, links)):
        env, output = folder / (name + "-setup.json"), folder / (name + ".json")
        config = dict(StartHour=23, DeliverySeconds=0, Links=routes,
                      World=dict(Start=start, Places=sites, Goods=stock, BagGrams=50000, SurveySeconds=3600),
                      Body=dict(Water=199, Energy=179, Pressure=999, Strain=1000))
        env.write_text(json.dumps(config, ensure_ascii=False), encoding="utf-8")
        run("--environment", env, "--rounds", 5, "--minutes", 1440, "--record", output)
        audit(load(output))
        run("--replay", output)


def main():
    evidence = {}
    totals = Counter()
    for name in ("town-normal", "town-away", "highland", "night"):
        path = BASE / f"{name}.json"
        evidence[name] = data = load(path)
        require(data["Source"] == "DeepSeek" and data["Rounds"] == len(data["Parts"]), name + " 档案不全")
        result = audit(data)
        run("--replay", path)
        print(name, len(data["Parts"]), "turns", dict(result), flush=True)
        totals.update(result)
    normal, away = evidence["town-normal"], evidence["town-away"]
    at = away["Away"]["After"]
    require(away["Away"]["Hours"] == 4 and normal["Environment"] == away["Environment"] and
            normal["Parts"][:at] == away["Parts"][:at], "两分支并非从同一真实前缀出发")
    a, b = (record["Parts"][at] for record in (normal, away))
    require(a["Physiology"]["Capacity"]["Points"] > b["Physiology"]["Capacity"]["Points"] and
            a["Physiology"]["State"]["IngestedWater"] == b["Physiology"]["State"]["IngestedWater"] and
            sum(s["Lost"] for s in b["Habitat"]["Stocks"]) > sum(s["Lost"] for s in a["Habitat"]["Stocks"]),
            "没有重现离开期间的身体消耗与物品变化")
    # 共同起点的两次新决定之前，额外四小时均未获配，处于室内且未进食或休息。
    delta = ticks(b["Run"]["Now"]) - ticks(a["Run"]["Now"])
    x, y = a["Physiology"]["State"], b["Physiology"]["State"]
    require(delta == away["Away"]["Hours"] * HOUR and x["Water"] - y["Water"] == 2 * delta and
            x["Energy"] - y["Energy"] == y["Pressure"] - x["Pressure"] == delta,
            "空闲时的额外消耗和睡眠压力不符合实际离开时间")
    require(all(totals[key] for key in ("consume", "carry", "survey", "ride", "rest", "sleep")), "真实记录覆盖不足")
    # 验证当前公开实验的关键见证。只绑定所保存的证据，不规定下一次自由运行必须做相同选择。
    night = evidence["night"]
    before, asleep, wake = night["Parts"][:3]
    require(any(e["Latest"]["Action"] == "sleep" and e["Latest"]["Stage"] == "Completed"
                for e in asleep["Run"]["Events"]) and
            ticks(before["Run"]["Now"]) < ticks(night["Delivery"]) < ticks(asleep["Run"]["Now"]) and
            ticks(asleep["Run"]["Now"]) == ticks(wake["Run"]["Events"][0]["At"]) and
            ticks(asleep["Run"]["Now"]) - ticks(before["Run"]["Now"]) ==
            before["Physiology"]["State"]["Pressure"] // 3 and not asleep["Message"]["Read"] and
            asleep["Physiology"]["State"]["Water"] < before["Physiology"]["State"]["Water"],
            "跨夜消耗、醒来时刻或阅读权限不符")
    slept = ticks(asleep["Run"]["Now"]) - ticks(before["Run"]["Now"])
    x, y = before["Physiology"]["State"], asleep["Physiology"]["State"]
    require(x["Water"] - y["Water"] == x["Energy"] - y["Energy"] == slept and
            x["Pressure"] - y["Pressure"] == 3 * slept and len(asleep["Run"]["Events"]) == 2,
            "跨夜实际耗用与安静环境下的恢复速度不符")
    trip = evidence["highland"]["Parts"]
    require(trip[16]["Run"]["Events"][0]["Latest"]["Stage"] == "Unsupported" and
            trip[16]["Habitat"]["Stocks"] == trip[15]["Habitat"]["Stocks"] and
            not trip[23]["Physiology"]["Capacity"]["Swallow"] and trip[30]["Physiology"]["Capacity"]["Swallow"]
            and not trip[30]["Habitat"]["Daylight"], "未复现受限意向、饱胀或昼夜归属")
    calls = {"role": Counter(), "dm": Counter()}
    turns = 0
    for record in evidence.values():
        unique = record["Parts"][at if record is away else 0:]
        turns += len(unique)
        for part in unique:
            for call in part["Agent"]["Calls"]:
                calls[call["Channel"]].update(call["Meter"])
    print("unique turns", turns, "usage", calls, flush=True)
    with TemporaryDirectory() as root:
        folder = Path(root)
        first, resumed, quiet = (folder / (n + ".json") for n in ("first", "resumed", "quiet"))
        run("--environment", MAP, "--minutes", 1440, "--rounds", 2, "--record", first)
        run("--resume", first, "--away", 2, 15, "--rounds", 3, "--record", resumed)
        run("--environment", MAP, "--minutes", 20, "--away", 2, 15, "--rounds", 4, "--record", quiet)
        for file in (first, resumed, quiet):
            audit(load(file))
            run("--replay", file)
        wake, sleeping = load(resumed), load(quiet)
        require(len(wake["Parts"]) == 5 and len(sleeping["Parts"]) == 2 and
                sleeping["End"]["Body"]["SleepLeft"] > 0 and wake["Parts"][2]["Physiology"]["Capacity"]["Awake"],
                "睡眠或醒来跨段失败")
        negative_cases(folder, load(first), sleeping)
        check_sizes(folder)
    print("World and Body replay, stocks, ingestion, attention, recovery and rejection checks passed.")


if __name__ == "__main__":
    main()
