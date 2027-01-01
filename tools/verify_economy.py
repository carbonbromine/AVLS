"""协议十三和十四的离线验收。按装配价表、行动、资金和物件重新记账，不解析角色或 DM 的台词。"""
from collections import Counter
from copy import deepcopy
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_habitat import HOUR, MINUTE, check_body, index, load, run, ticks
from verify_mind import DATA, ROOT, require

BASE = DATA / "economy"
MAP = ROOT / "samples/Avls.MindLab/Environments/market.json"
SECOND = MINUTE // 60


def append_receipt(history, rows, where):
    """插件只保留尾部十六笔。按每段最多一笔同类流水还原完整序列，包含零扣款的拒付。"""
    latest = None
    if rows and rows[-1]["Number"] > len(history):
        latest = rows[-1]
        require(latest["Number"] == len(history) + 1, where + " 跳号")
        history.append(latest)
    require(rows == history[-16:], where + " 旧凭据被更改或提前删除")
    return latest


class Ledger:
    protocols = (13, 14)

    def arrival(self, link, at):
        return at + link["Minutes"] * MINUTE

    def __init__(self, record):
        self.env = env = record["Environment"]
        self.timed = record["Protocol"] == 15
        require(self.timed or not any("Shift" in job for job in record["Jobs"]) and
                not any("Service" in link for link in env["Links"]), "历史协议不能混入班表")
        self.seed = env["Economy"]
        self.cash, self.employer = self.seed["OpeningFen"], self.seed["EmployerFen"]
        self.jobs = index(record["Jobs"])
        self.skills = {j["Skill"]: 0 for j in self.jobs.values()}
        self.tools = set()
        self.ready_at_start = {}
        self.catalog = {}
        self.income = {}
        for provider, items, field in (("world", env["World"]["Goods"], "Price"), ("transit", env["Links"], "Fare")):
            for item in items:
                if field in item:
                    price = item[field]
                    require(price["Code"] not in self.catalog and price["Fen"] > 0, "价目异常")
                    self.catalog[price["Code"]] = (provider, item, price)
                    self.income[price["Seller"]] = 0
        self.here = env["World"]["Start"]
        self.started, self.rides, self.done = {}, {}, set()
        self.payments, self.wages = [], []
        self.sold, self.actions = Counter(), Counter()

    def step(self, part, where):
        account, location = part["Economy"], part["World"]["Here"]
        market = account["Market"]
        events = {}
        admitted = {}
        completed = Counter()
        for event in part["Run"]["Events"]:
            status = event["Latest"]
            key, action, stage, at = (status["OperationKey"], status["Action"], status["Stage"], ticks(event["At"]))
            require(self.timed or action not in {"attend", "waitride"}, where + " 旧版出现班次行动")
            if stage == "Admitted":
                admitted[status["ActivityId"]] = (action, at)
            if stage in {"Running", "Accepted"} and key not in self.started:
                self.started[key] = (action, at)
                events[key, stage] = (action, at)
                if action in {"engage", "attend"}:
                    self.ready_at_start[key] = self.tools.copy()
            if stage in {"Completed", "Declined"}:
                require(key > 0 and key not in self.done, where + " 重放原尝试")
                self.done.add(key)
                events[key, stage] = (action, at)
                if stage == "Completed":
                    # 即时动作可从准入直接完成。它们也要有同刻同一活动的准入证据。
                    if key not in self.started:
                        require(action in {"reply", "sleep"} and
                                admitted.get(status["ActivityId"]) == (action, at), where + " 无准入的即时行动")
                    else:
                        require(self.started[key][0] == action, where + " 行动被调换")
                    completed[action] += 1
                    if action == "statement":
                        require(at - self.started[key][1] >= self.seed["WalletSeconds"] * SECOND, where + " 查账时间不足")
        self.actions.update(completed)

        # 一次有效劳动最多转移一笔约定工资。单纯练习必须只增加一级技能。
        wage = append_receipt(self.wages, account["Recent"], where)
        before = self.skills
        self.skills = {row["Name"]: row["Level"] for row in account["Skills"]}
        diff = {name: value - before[name] for name, value in self.skills.items() if value != before[name]}
        require(before.keys() == self.skills.keys() and len(self.skills) == len(account["Skills"]) and
                all(change == 1 and self.skills[name] <= 3 for name, change in diff.items()) and
                len(diff) + bool(wage) == completed["engage"] + completed["attend"], where + " 练习或劳动缺少完成事实")
        if wage:
            job, key = self.jobs[wage["Job"]], wage["OperationKey"]
            level = before[job["Skill"]]
            duration = max(1, job["WorkMinutes"] - (level - job["Minimum"])) * MINUTE
            require(level >= job["Minimum"] and wage["Fen"] == job["PayFen"] and
                    events.get((key, "Completed")) == ("attend" if "Shift" in job else "engage", wage["At"]) and
                    wage["At"] - self.started[key][1] >= duration, where + " 工资与职位或终态不匹配")
            if "RequiredTool" in job:
                require(job["RequiredTool"] in self.ready_at_start[key] & self.tools, where + " 上工或交付时未持有所需工具")
                self.actions["equipped_work"] += 1
            self.cash += job["PayFen"]
            self.employer -= job["PayFen"]
            self.actions["wage"] += 1
        elif diff:
            skill, = diff
            study = next(j for j in self.jobs.values() if j["Skill"] == skill)
            (key, end), = [(k, t) for (k, s), (a, t) in events.items() if s == "Completed" and a == "engage"]
            require(end - self.started[key][1] >= study["StudyMinutes"] * MINUTE, where + " 练习时间不足")

        receipt = append_receipt(self.payments, market["Recent"], where)
        route = None
        if receipt:
            key, at = receipt["OperationKey"], receipt["At"]
            provider, item, price = self.catalog[receipt["Price"]["Code"]]
            passage = provider == "transit"
            action = "ride" if passage else "buy" if item["Portable"] else "serve"
            paid = self.cash >= price["Fen"]
            stage = ("Accepted" if passage else "Completed") if paid else "Declined"
            require(receipt["Price"] == price and receipt["Provider"] == provider and receipt["Paid"] == paid
                    and events.get((key, stage)) == (action, at) and
                    self.here == item["Origin" if passage else "Site"] and
                    (len(self.payments) < 2 or self.payments[-2]["OperationKey"] < key), where + " 价格、归属或交付错误")
            if paid:
                if passage:
                    route = item
                else:
                    seconds = item.get("PickupSeconds", 30) if item["Portable"] else item["Seconds"]
                    require(at - self.started[key][1] >= seconds * SECOND and self.here == location,
                            where + " 取货或服务时间不足")
                    self.sold[item["Id"]] += 1
                self.cash -= price["Fen"]
                self.income[price["Seller"]] += price["Fen"]
                self.actions["paid_" + action] += 1
            else:
                self.actions["insufficient"] += 1
            require(receipt["BalanceAfter"] == self.cash, where + " 小票余额错误")

        for (key, stage), (action, at) in events.items():
            if action == "ride" and stage == "Accepted":
                self.rides[key] = [route] if route else [
                    link for link in self.env["Links"] if link["Origin"] == self.here and "Fare" not in link]
                require(self.rides[key], where + " 未购票或不存在的路线")
                self.here = "enroute"
            elif action == "ride" and stage == "Completed":
                require(any(link["Destination"] == location and
                            self.arrival(link, self.started[key][1]) == at for link in self.rides.pop(key)),
                        where + " 票种、到达地或行程不符")
                self.here = location
        require(self.here == location, where + " 无行程到达")
        spent = sum(self.income.values())
        require(self.cash == account["Balance"] >= 0 and self.employer == account["Treasury"] >= 0 and
                market["Spent"] == spent and len(self.income) == len(market["Merchants"]) and
                self.income == {m["Name"]: m["Fen"] for m in market["Merchants"]} and
                self.cash + self.employer + spent == self.seed["OpeningFen"] + self.seed["EmployerFen"],
                where + " 钱包、雇主或收款方不守恒")
        return completed


def audit(record, ledger_type=Ledger):
    live = record["Source"] == "DeepSeek"
    require(record["Protocol"] in ledger_type.protocols and record["Source"] in ("DeepSeek", "Offline") and
            not record["Thinking"] and "Profile" not in record, "非公开经济档案")
    ledger = ledger_type(record)
    world = ledger.env["World"]
    goods = index(world["Goods"])
    start = last = ticks(record["Start"])
    previous = {k: dict(Location=g["Site"], Used=0, Discarded=0, Found=not g["Hidden"]) for k, g in goods.items()}
    before = {k: ledger.env["Body"][k] * MINUTE for k in ("Water", "Energy")}
    meters = {"role": Counter(), "dm": Counter()}
    frames = record["Parts"] + ([record["End"]] if "End" in record else [])
    for number, part in enumerate(frames, 1):
        where = f"第 {number} 段"
        now = ticks(part["Run"]["Now"])
        space, body = part["Habitat"], part["Physiology"]
        stock = index(space["Stocks"])
        state = body["State"]
        require(start == ledger.env["StartHour"] * HOUR and space["Started"] == start and
                now >= last and stock.keys() == goods.keys(), where + " 时间或批次错误")
        if part is not record.get("End"):
            opening, = [e for e in part["Run"]["Events"] if e.get("Decision")]
            require(opening["Decision"]["Turn"] == number and opening["Decision"]["Status"] == "Committed" and
                    bool(part["Agent"]) == live and part["Run"]["Turns"] == 1, where + " 决定归属错误")
            if live:
                for call in part["Agent"]["Calls"]:
                    meters[call["Channel"]].update(call["Meter"])
            for focus in (part.get("Moment") or {}).get("Selected", []):
                if focus["Source"] == "world" and focus["Topic"].startswith("item_"):
                    key = focus["Topic"][5:]
                    item = previous[key]
                    require(item["Found"] and (item["Location"] in {"bag", ledger.here} or
                            ("Price" in goods[key] and ledger.here == goods[key]["Site"])), where + " 远程或隐藏物件泄露")
        else:
            require(not part["Run"]["Events"] and part["Run"]["Stop"] == "Horizon" and "Agent" not in part,
                    where + " 空窗伪造行动")
        completed = ledger.step(part, where)
        mass = water = energy = 0
        changes = Counter()
        for key, g in goods.items():
            prior, row = previous[key], stock[key]
            left, used, lost, discarded, added = (row[k] for k in ("Left", "Used", "Lost", "Discarded", "Added"))
            owned = left + used + lost + discarded
            price = "Price" in g
            require(min(left, used, lost, discarded, added) >= 0 and used >= prior["Used"] and
                    row["Found"] == (not g["Hidden"] or g["Site"] in space["Searched"]) and
                    price == ("Shelf" in row), (where, key, "归属或可见性错误"))
            if price:
                shelf = row["Shelf"]
                sold = shelf["Sold"]
                require(0 <= shelf["Remaining"] <= g["Count"] and shelf["Spoiled"] >= 0 and
                        g["Count"] + added == shelf["Remaining"] + sold + shelf["Spoiled"] and
                        sold == owned == ledger.sold[key] and (g["Portable"] or used == sold) and
                        left <= 100, (where, key, "已售、库存和付款不一致"))
                if sold > prior.get("Shelf", {}).get("Sold", 0):
                    require(prior["Found"] and (not g["Portable"] or row["Location"] == "bag"), where + " 未交货")
                    changes["buy" if g["Portable"] else "serve"] += 1
            else:
                require(g["Count"] + added == owned, (where, key, "公共物品份数不符"))
            if used > prior["Used"]:
                require(prior["Found"] and row["Location"] in {"bag", ledger.here}, where + " 隔空使用")
                changes["ingested"] += used - prior["Used"]
            mass += g["Grams"] * (left + lost) if row["Location"] == "bag" else 0
            water += used * g["Water"]
            energy += used * g["Energy"]
        require(all(changes[k] == completed[k] for k in ("buy", "serve")) and
                changes["ingested"] == completed["serve"] + completed["consume"] and
                (water, energy) == (state["IngestedWater"], state["IngestedEnergy"]) and
                mass == space["Grams"] <= world["BagGrams"] and body["Capacity"]["Location"] == ledger.here,
                where + " 交付、摄入、负重或身体位置不符")
        check_body(body, before, now - last, mass, part["Body"]["SleepLeft"] == 0, where)
        ledger.tools = {g["Tool"] for k, g in goods.items() if "Tool" in g and stock[k]["Location"] == "bag"
                        and stock[k]["Left"] > 0 and stock[k]["Found"]}
        for permitted in ledger.ready_at_start.values():
            permitted.intersection_update(ledger.tools)
        previous, before, last = stock, state, now
    if live:
        require(dict(meters["role"]) == record["Role"] and dict(meters["dm"]) == record["Meaning"], "调用用量不符")
    return ledger.actions


def check_witnesses(records):
    # 下列见证只限定本次存档，不规定下一次自由运行要选择什么。
    a, b = records["cash"]["Parts"], records["wallet"]["Parts"]
    require(not a[7]["Economy"]["Market"]["Recent"][0]["Paid"] and
            [a[i]["Economy"]["Balance"] for i in (7, 9, 12, 14)] == [0, 1200, 950, 950] and
            a[12]["Habitat"]["Grams"] == 420 and a[12]["Physiology"]["State"]["IngestedWater"] == 0 and
            a[14]["Habitat"]["Grams"] == 0 and a[14]["Physiology"]["State"]["PendingWater"] == 350 * MINUTE,
            "未复现拒付、收入、购买、随后饮用的顺序")
    require([b[i]["Economy"]["Balance"] for i in (10, 14, 18, 20)] == [0, 0, 1200, 850] and
            b[20]["Physiology"]["State"]["IngestedEnergy"] == 140, "未复现个人项目、职业劳动和现场服务的差别")
    high, low = records["harbor"], records["frugal"]
    copy = deepcopy(low["Environment"])
    copy["Economy"]["OpeningFen"] = 1500
    require(copy == high["Environment"] and low["Environment"]["Economy"]["OpeningFen"] == 379 and
            all(high[k] == low[k] for k in ("Persona", "Jobs", "Projects", "Perception")), "对照条件不符")
    fast, slow = high["Parts"], low["Parts"]
    x, y = (p[10]["Physiology"]["State"] for p in (fast, slow))
    delta = ticks(slow[10]["Run"]["Now"]) - ticks(fast[10]["Run"]["Now"])
    require(fast[9]["Physiology"] == slow[9]["Physiology"] and fast[9]["Run"]["Now"] == slow[9]["Run"]["Now"] and
            delta == 38 * MINUTE and x["Water"] - y["Water"] == 2 * delta and
            x["Energy"] - y["Energy"] == y["Pressure"] - x["Pressure"] == delta and
            fast[10]["Economy"]["Market"]["Spent"] == 380 and slow[10]["Economy"]["Market"]["Spent"] == 0,
            "实际行程、票款或旅途消耗不符")
    require(fast[23]["Habitat"]["Grams"] == 330 and fast[23]["Economy"]["Balance"] == 440 and
            fast[18]["Physiology"]["State"]["IngestedWater"] == fast[23]["Physiology"]["State"]["IngestedWater"] and
            slow[16]["Physiology"]["Capacity"]["Points"] < 50 and slow[16]["Physiology"]["Workload"] == 0 and
            slow[19]["Run"]["Events"][0]["Latest"]["Stage"] == "Unsupported" and
            slow[-1]["Economy"]["Balance"] == 379 and not slow[-1]["Economy"]["Market"]["Recent"],
            "携带、失去获配、意向未执行或余额不符")
    plain, stated = records["studio-plain"], records["studio"]
    require(plain["Protocol"] == stated["Protocol"] == 14 and
            all(plain[k] == stated[k] for k in ("Persona", "Environment", "Jobs", "Perception")) and
            [{**x, "DiscloseTerms": True} for x in plain["Projects"]] == stated["Projects"],
            "个人项目说明之外的初始条件发生变化")
    old, new = plain["Parts"], stated["Parts"]
    require(old[14]["Economy"]["Balance"] == old[16]["Economy"]["Balance"] == 470 and
            len(old[14]["Projects"]["Finished"]) == len(new[15]["Projects"]["Finished"]) == 1 and
            new[15]["Economy"]["Balance"] == 470 and new[17]["Economy"]["Balance"] == 1120 and
            new[22]["Economy"]["Balance"] == 570 and new[-1]["Economy"]["Balance"] == 1220 and
            len(new[-1]["Economy"]["Recent"]) == 3 and len(new[-1]["Projects"]["Finished"]) == 2,
            "个人项目、工资、实际收支未分开")
    reserve, rested = records["reserve"], records["rested"]
    setup = deepcopy(stated["Environment"])
    setup["Economy"]["OpeningFen"] = 600
    require(reserve["Environment"] == setup and all(stated[k] == reserve[k] == rested[k] for k in
            ("Persona", "Projects", "Jobs", "Perception")), "创意园对照初始条件不符")
    setup["Body"].update(Water=820, Energy=750)
    require(rested["Environment"] == setup and reserve["Parts"][10]["Habitat"]["Grams"] == 400,
            "身体储备对照或首次购买不符")
    turns = rested["Parts"]
    wages = turns[-1]["Economy"]["Recent"]
    require([w["Fen"] for w in wages] == [650, 1450, 1450] and wages[1]["Job"] == wages[2]["Job"] and
            [ticks(turns[i]["Run"]["Now"]) - ticks(turns[i]["Run"]["Events"][0]["At"])
             for i in (11, 29)] == [5 * MINUTE, 4 * MINUTE] and
            index(turns[9]["Habitat"]["Stocks"])["pack"]["Shelf"]["Sold"] == 1 and
            all(t["Habitat"]["Grams"] == 840 for t in turns[9:]) and
            turns[-1]["Economy"]["Market"]["Spent"] == 600 and turns[-1]["Economy"]["Balance"] == 3550 and
            turns[-1]["Economy"]["Treasury"] == 50 and
            "没有可接的付费任务" in turns[34]["Run"]["Events"][0]["Decision"]["Experience"],
            "工具复用、熟练度、付款或雇主预算边界不符")


def negative_cases(folder, sample):
    bad, output = folder / "bad.json", folder / "output.json"

    def save(data):
        bad.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")

    # 独立核账和完整运行重演必须各自发现同一处伪造。
    for field in ("price", "merchant", "wage", "shelf", "delivery"):
        altered = deepcopy(sample)
        part = altered["Parts"][12]
        account = part["Economy"]
        market = account["Market"]
        if field == "price":
            market["Recent"][-1]["Price"]["Fen"] -= 1
        elif field == "merchant":
            market["Merchants"][0]["Fen"] += 1
        elif field == "wage":
            account["Recent"][0]["OperationKey"] += 1
        elif field == "shelf":
            index(part["Habitat"]["Stocks"])["tea"]["Shelf"]["Sold"] += 1
        else:
            market["Recent"][-1]["At"] -= 1
        try:
            audit(altered)
        except ValueError:
            pass
        else:
            raise ValueError("独立核账漏过伪造 " + field)
        save(altered)
        run("--replay", bad, error="与记录不同")

    for field in ("missing", "duplicate", "wallet", "overflow", "price"):
        env = deepcopy(sample["Environment"])
        if field == "missing":
            del env["Economy"]
        elif field == "duplicate":
            fare, = [link["Fare"] for link in env["Links"] if "Fare" in link]
            fare["Code"] = env["World"]["Goods"][0]["Price"]["Code"]
        elif field == "wallet":
            env["Economy"]["WalletSeconds"] = 0
        elif field == "overflow":
            env["Economy"]["OpeningFen"] = 2 ** 63 - 1
        else:
            env["World"]["Goods"][0]["Price"]["Fen"] = 0
        save(env)
        run("--environment", bad, error="参数无效")
    run("--environment", MAP, "--habitat", error="不能与其他模式混用")
    first = folder / "first.json"
    run("--environment", MAP, "--minutes", 300, "--rounds", 3, "--record", first)
    altered = load(first)
    altered["Parts"][0]["Economy"]["Market"]["Spent"] += 1
    save(altered)
    run("--resume", bad, "--rounds", 1, "--record", output, error="与记录不同")
    require(not output.exists(), "非法前缀被续写")
    run("--resume", first, "--rounds", 3, "--record", output)
    data = load(output)
    require(data["Protocol"] == 14 and len(data["Parts"]) == 6 and data["Parts"][:3] == load(first)["Parts"],
            "正常续跑改变已验证前缀或版本错误")
    audit(data)
    run("--replay", output)
    default = folder / "default.json"
    run("--market", "--minutes", 300, "--rounds", 6, "--record", default)
    require(data == load(default), "内置经济环境、外部环境及连续执行结果不一致")


def check_limits(folder):
    # 最长的价目文字、货架和随身物件摘要另有宿主测试。这里同时压满地点、线路和物件主题数。
    goods = []
    for i in range(12):
        item = dict(Id=f"g{i:031}", Name="物" * 18 + f"{i:02}", Site="s0", Count=100, Grams=50000,
                    Price=dict(Code=f"p{i:031}", Seller="铺" * 12, Fen=10000000), PickupSeconds=3600)
        if i % 2:
            item.update(Water=450, Use="喝" * 38 + f"{i:02}")
        else:
            item.update(Tool="绘图工具")
        goods.append(item)
    places = [dict(Id=f"s{i}", Name=f"场地{i}") for i in range(32)]
    links = [dict(Origin="s0", Destination=f"s{i}", Phrase=f"到场地{i}", Minutes=1440,
                  Fare=dict(Code=f"route{i}", Seller="客运", Fen=10000000)) for i in range(1, 5)]
    config = dict(World=dict(Start="s0", Places=places, Goods=goods, BagGrams=50000),
                  Body=dict(Water=195, Energy=150, Pressure=200), Links=links,
                  Economy=dict(OpeningFen=2 ** 63 - 1, EmployerFen=0, WalletSeconds=1))
    environment, maximum, short = [folder / (key + ".json") for key in ("wide", "maximum", "short")]
    environment.write_text(json.dumps(config, ensure_ascii=False), encoding="utf-8")
    run("--environment", environment, "--minutes", 1440, "--rounds", 6, "--record", maximum)
    run("--market", "--minutes", 1, "--rounds", 8, "--record", short)
    audit(load(maximum))
    run("--replay", maximum)
    record = load(short)
    audit(record)
    run("--replay", short)
    final = record["Parts"][-1]
    require(final["Run"]["Stop"] == "Horizon" and not final["Economy"]["Recent"] and
            not final["Economy"]["Market"]["Spent"],
            "到达时限时提前取得工资或扣款")


def main():
    records, meters = {}, {"Role": Counter(), "Meaning": Counter()}
    for name in ("cash", "wallet", "harbor", "frugal", "studio-plain", "studio", "reserve", "rested"):
        file = BASE / (name + ".json")
        records[name] = data = load(file)
        require(data["Source"] == "DeepSeek" and len(data["Parts"]) == data["Rounds"], name + " 实测档不完整")
        counts = audit(data)
        run("--replay", file)
        for source in meters:
            meters[source].update(data[source])
        print(name, data["Rounds"], "turns", dict(counts), flush=True)
    check_witnesses(records)
    print("Recorded usage", meters, flush=True)
    with TemporaryDirectory() as root:
        negative_cases(Path(root), records["cash"])
        check_limits(Path(root))
    print("Economy replay, independent balances, physical deliveries, rejection and resume checks passed.")


if __name__ == "__main__":
    main()
