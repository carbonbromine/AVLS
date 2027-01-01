"""共同生活验收。按每人事件、实物交接与公共规则复算，再从空应用正反安装重演。"""
from collections import Counter, defaultdict
from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory

from verify_economy import append_receipt, SECOND
from verify_habitat import HOUR, MINUTE, check_body, index, load, ticks
from verify_mind import APP, DATA, ROOT, require

BASE = DATA / "commons"
DAY = 24 * HOUR


def run(*args, reject=False):
    env = os.environ.copy()
    env.pop("DEEPSEEK_API_KEY", None)
    result = subprocess.run(["dotnet", str(APP), "--community", *map(str, args)], cwd=ROOT, env=env,
                            capture_output=True, encoding="utf-8", timeout=180)
    require(result.returncode == int(reject), (args, result.returncode, result.stderr[-280:]))
    if reject:
        require("DEEPSEEK_API_KEY" not in result.stderr and "完整核对前缀" not in result.stdout,
                (args, "没有在启用服务前阻止错误前缀"))
    else:
        require("完整核对前缀" in result.stdout and "共同世界" in result.stdout, "缺少完整重演")


def keyed(rows, names):
    require([row["Member"] for row in rows] == names, "成员串位、重复或缺失")
    return {row["Member"]: row for row in rows}


def channels(person, decision, previous, meters, label):
    agent = person["Agent"]
    calls = agent["Calls"]
    require(bool(calls) == bool(decision) == bool(agent["View"]), label + " 空闲者调用了模型或决定缺失")
    if not decision:
        return
    require(decision["Status"] == "Committed" and decision["Intention"] and decision["Turn"] > 0,
            label + " 没有本人的有效表态")
    require(not any(s in decision["Experience"] for s in (
        "lc.mind.", "lc.dm.", "employer.audit", "commons.audit", "OperationKey", "ActivityId")), label + " 内部字段")
    require(1 <= len(calls) <= 7 and calls[0]["Channel"] == "role", label + " 错误的角色通道")
    seen_dm = False
    for call in calls:
        ch, meter = call["Channel"], call["Meter"]
        require(ch in meters and meter["Calls"] == meter["Reported"] == 1 and
                meter["Total"] == meter["Prompt"] + meter["Completion"] and
                meter["Prompt"] == meter["Hit"] + meter["Miss"] and min(meter.values()) >= 0 and
                re.fullmatch("[A-F0-9]{64}", call["InputHash"]), label + " 请求或用量错误")
        meters[ch].update(meter)
        if ch == "role":
            wire = call["Wire"]
            scope = wire["Prior"]
            require(not seen_dm and len(wire["Ids"]) == len(call["Tools"]) and
                    re.fullmatch("[A-F0-9]{64}", wire["ReplyHash"]) and
                    0 <= scope["Turns"] <= 16 and 0 <= scope["Bytes"] <= 49152 and
                    scope["Turns"] + scope["Dropped"] == previous, label + " 本人历史、预算或工具配对错误")
        else:
            require("Wire" not in call, label + " DM 混入了角色历史")
            seen_dm = True


def window(shift, at):
    start = shift["Opens"] * MINUTE
    opening = at - (at - start) % DAY
    return opening, opening + (shift["Closes"] - shift["Opens"]) * MINUTE % DAY


def expires(g, origin, at):
    """从申请时刻计算本次窗口，不能用次日重新开门的事实推断之前始终有效。"""
    ends = []
    if g["LifeMinutes"]:
        ends.append(origin + g["LifeMinutes"] * MINUTE)
    if hours := g.get("Hours"):
        opening = at - (at - hours["Opens"] * HOUR) % DAY
        ends.append(opening + (hours["Closes"] - hours["Opens"]) * HOUR % DAY)
    return min(ends, default=None)


def check_availability(g, claim, origin, now, label):
    at, changed, phase = claim["At"], claim["Changed"], claim["Phase"]
    require(origin <= at <= changed <= now, label + " 物件申请或交接时间错误")
    until = expires(g, origin, at)
    if until is not None:
        require(at < until and changed <= until and
                (phase != "Held" or now < until) and (phase != "Taken" or changed < until),
                label + " 物品到期或关门后仍在占用或交付")


def line(names, candidates, offset, last):
    # 与 C# 的相对下标排序不同，直接转动全体表，再过滤没有参与这一批的人。
    n = (names.index(last) + 1 if last else offset) % len(names)
    return [name for name in names[n:] + names[:n] if name in candidates]


class Personal:
    """只跟踪一个人的实际业务。键的唯一性和所有旧流水都只在本人范围内检查。"""

    def __init__(self, seed, env, jobs, goods):
        self.goods, self.jobs = goods, jobs
        body = seed["Body"] or env["Body"]
        self.body = {k: v * MINUTE for k, v in body.items()}
        self.cash = seed["OpeningFen"] if seed["OpeningFen"] is not None else env["Economy"]["OpeningFen"]
        self.capacity = seed["BagGrams"] if seed["BagGrams"] is not None else env["World"]["BagGrams"]
        self.here = seed["Start"] or env["World"]["Start"]
        self.skills = {j["Skill"]: 0 for j in jobs.values()}
        self.catalog = {}
        self.merchants = {}
        for provider, items, field in (("world", goods.values(), "Price"), ("transit", env["Links"], "Fare")):
            for item in items:
                if price := item.get(field):
                    self.catalog[price["Code"]] = provider, item, price
                    self.merchants[price["Seller"]] = 0
        self.before = {k: dict(Added=0, Used=0, Lost=0, Left=0, Discarded=0) for k in goods}
        for lot in seed.get("OpeningBag", []):
            self.before[lot["Id"]].update(Added=lot["Units"], Left=lot["Units"], Location="bag")
        self.links = {(link["Origin"], "fare_" + link["Fare"]["Code"] if link.get("Fare") else link["Destination"]): link
                      for link in env["Links"]}
        self.turns = 0
        self.started = {}
        self.wages, self.receipts = [], []
        self.last_move = None

    def step(self, data, site, bid, events, elapsed, counts, label, entries=()):
        completed = {}
        for event in events:
            review = event["Latest"]
            action, key, stage, at = review["Action"], review["OperationKey"], review["Stage"], ticks(event["At"])
            if stage in {"Running", "Accepted"} and key > 0:
                first = self.started.setdefault(key, (action, at))
                require(first[0] == action, label + " 同一尝试换了行动")
            if stage in {"Completed", "Declined", "Interrupted", "Accepted"}:
                completed.setdefault((key, stage), (action, at))
        for purpose, _ in completed.values():
            require(bool(purpose), label + " 行动归属为空")

        wallet = data["Wallet"]
        wage = append_receipt(self.wages, wallet["Recent"], label)
        receipt = append_receipt(self.receipts, wallet["Market"]["Recent"], label)
        before = self.skills
        self.skills = {r["Name"]: r["Level"] for r in wallet["Skills"]}
        require(before.keys() == self.skills.keys() and len(self.skills) == len(wallet["Skills"]) and
                all(self.skills[k] in (v, v + 1) and self.skills[k] <= 3 for k, v in before.items()),
                label + " 非法技能变化")
        increases = sum(self.skills[k] > v for k, v in before.items())
        require(increases + bool(wage) == sum(stage == "Completed" and a in {"attend", "engage"}
                                            for (_, stage), (a, _) in completed.items()), label + " 学习或工资未兑现")
        if wage:
            j, key = self.jobs[wage["Job"]], wage["OperationKey"]
            level = before[j["Skill"]]
            required = max(1, j["WorkMinutes"] - level + j["Minimum"]) * MINUTE
            action = "attend" if j.get("Shift") else "engage"
            require(bid["Phase"] == "Taken" and bid["Key"] == key and bid["Resource"] == j["Id"] and
                    level >= j["Minimum"] and wage["Fen"] == j["PayFen"] and bid["Changed"] == wage["At"] and
                    self.started[key] == (action, bid["At"]) and wage["At"] - bid["At"] >= required and
                    completed.get((key, "Completed")) == (action, wage["At"]), label + " 本人工作与收入不符")
            if shift := j.get("Shift"):
                opening, close = window(shift, bid["At"])
                last = next(r["Last"] for r in wallet["Roster"] if r["Job"] == j["Id"])
                require(last["OperationKey"] == key and last["Result"] == "Paid" and
                        last["Required"] == last["Effective"] == required and
                        last["Site"] == shift["Site"] == site["Here"] and last["StartedAt"] == bid["At"] and
                        last["OpensAt"] == opening and last["ClosesAt"] == close and
                        last["EndedAt"] == wage["At"] <= last["FinishBy"] == min(close, bid["At"] + 4 * required),
                        label + " 到岗、时间或考勤凭据不符")
            self.cash += wage["Fen"]
            counts["wages"] += 1

        # 同一正边界先完成原商户交付，再协调个人交割。更早的私人收支可用于后续消费。
        earlier = sum(r["Fen"] for r in entries if receipt and r["At"] < receipt["At"])
        self.cash += earlier
        purchase = None
        if receipt:
            provider, item, price = self.catalog[receipt["Price"]["Code"]]
            key, at = receipt["OperationKey"], receipt["At"]
            ride = provider == "transit"
            paid = self.cash >= price["Fen"]
            action = "ride" if ride else "buy" if item["Portable"] else "serve"
            stage = ("Accepted" if ride else "Completed") if paid else "Declined"
            require(receipt["Provider"] == provider and receipt["Price"] == price and receipt["Paid"] == paid and
                    completed.get((key, stage)) == (action, at) and self.here == item["Origin" if ride else "Site"],
                    label + " 小票或支付时机错误")
            if paid:
                if not ride:
                    purchase = item["Id"], key, at
                self.cash -= price["Fen"]
                self.merchants[price["Seller"]] += price["Fen"]
                counts["paid_" + action] += 1
            else:
                counts["insufficient"] += 1
            require(receipt["BalanceAfter"] == self.cash, label + " 付款后余额错误")
        self.cash += sum(r["Fen"] for r in entries) - earlier
        require(wallet["Treasury"] == 0 and wallet["Balance"] == self.cash >= 0 and
                wallet["Market"]["Spent"] == sum(self.merchants.values()) and
                {m["Name"]: m["Fen"] for m in wallet["Market"]["Merchants"]} == self.merchants,
                label + " 本人余额或收款方错误")

        where = data["World"]["Here"]
        require(where == site["Here"] == data["Body"]["Capacity"]["Location"], label + " 出现不同位置")
        if self.here != where:
            trip = data["Transit"]["Latest"]
            require(trip and (self.here == "enroute" or trip["Origin"] == self.here) and
                    where == (trip["Destination"] if trip["ArrivedAt"] is not None else "enroute") and
                    self.started[trip["OperationKey"]] == ("ride", trip["BoardedAt"]) and
                    (trip["ArrivedAt"] is None or trip["ArrivedAt"] == trip["Due"]), label + " 异地移动没有对应行程")
            link = self.links[trip["Origin"], trip["Route"]]
            require(link["Destination"] == trip["Destination"] and
                    trip["Due"] == trip["Departure"] + link["Minutes"] * MINUTE and
                    trip["Departure"] >= trip["BoardedAt"], label + " 路线或通勤时长不符")
            if link.get("Fare"):
                require(any(t["OperationKey"] == trip["OperationKey"] and t["Paid"] and t["Price"] == link["Fare"]
                            for t in self.receipts), label + " 缺少已付款的车票")
        self.here = where
        move = site["Last"] if site["Last"]["Key"] and self.last_move != site["Last"] else None
        self.last_move = site["Last"]
        if move:
            k, key, time = move["Id"], move["Key"], move["At"]
            require(move["Units"] and move["Site"] == where != "enroute", label + " 非现场交接")
            action = "store" if move["Units"] < 0 else site["Claim"]["Purpose"]
            require(completed.get((key, "Completed")) == (action, time), label + " 交接键与实际完成不符")
            g = self.goods[k]
            delay = dict(carry=30, store=30, serve=g["Seconds"], consume=g["Seconds"], buy=g.get("PickupSeconds", 30))
            require(time - self.started[key][1] >= delay[action] * SECOND, label + " 提前交付")
            if move["Units"] > 0:
                c = site["Claim"]
                require(c["Key"] == key and c["Phase"] == "Taken" and c["Changed"] == time and
                        c["Resource"] == k and c["Units"] == move["Units"], label + " 领用前无有效份额")
                counts["taken_" + action] += 1
            if g.get("Price"):
                require(purchase == (k, key, time) and move["Units"] == 1, label + " 公共出售与付款不一致")
                purchase = None
        require(purchase is None, label + " 付款但没有交付")

        bag = data["Habitat"]
        current = index(bag["Stocks"])
        require(self.goods.keys() == current.keys(), label + " 批次变化")
        grams = 0
        for k, s in current.items():
            change = move["Units"] if move and k == move["Id"] else 0
            change += sum(r["Units"] for r in entries if r["Asset"] == k)
            old = self.before[k]
            require(s["Added"] - old["Added"] == change and s["Used"] >= old["Used"] and
                    min(s["Left"], s["Lost"], s["Discarded"]) >= 0 and
                    s["Added"] == s["Left"] + s["Used"] + s["Lost"] + s["Discarded"] and "Shelf" not in s,
                    label + " 个人持有量重复或缺失")
            if s["Location"] == "bag":
                grams += (s["Left"] + s["Lost"]) * self.goods[k]["Grams"]
        self.before = current
        require(bag["Grams"] == grams <= self.capacity, label + " 实际负重不符")
        body = data["Body"]
        for x in ("Water", "Energy"):
            require(sum(self.goods[k][x] * s["Used"] for k, s in current.items()) == body["State"]["Ingested" + x],
                    label + " 实际摄入与个人使用不符")
        check_body(body, self.body, elapsed, grams, data["Vitals"]["SleepLeft"] == 0, label)
        self.body = body["State"]
        return wage, move


def arrivals(names, prev, curr, at, label):
    fresh = defaultdict(dict)
    held = Counter()
    for m in names:
        c, old = curr[m]["Claim"], prev.get(m, {}).get("Claim", {})
        key = c["Key"]
        if old.get("Phase") == "Held":
            held[old["Resource"]] += old["Units"]
        if key == old.get("Key", 0):
            if old and old != c:
                require(old["Phase"] in {"Pending", "Held"} and
                        all(old[k] == c[k] for k in ("At", "Resource", "Purpose", "Units")) and
                        c["Phase"] in {"Held", "Taken", "Released", "Denied"}, label + " 改写已有申请")
            continue
        require(key > old.get("Key", 0) and c["At"] == at and c["Units"] > 0 and
                c["Phase"] in {"Held", "Denied", "Taken", "Released"} and c["Changed"] > at, label + " 新申请或时序错误")
        if c["Phase"] in {"Held", "Denied"}:
            require(c["Changed"] == at + 1, label + " 未按同刻申请统一裁决")
        fresh[c["Resource"]][m] = c
    return fresh, held


def result(contenders, awarded, totals, tag, label):
    for name, claim in contenders.items():
        require((claim["Phase"] != "Denied") == (name in awarded), label + " 获配者与独立计算不同")
    if len(awarded) < len(contenders):
        totals[tag + "_denied"] += len(contenders) - len(awarded)
        if awarded:
            totals[tag + "_contests"] += 1


def audit(doc, social=None):
    protocols = (16, 17) if social is None else (18,)
    require(doc["Protocol"] in protocols and doc["Source"] == "DeepSeek" and 1 <= len(doc["Parts"]) <= 96, "协议或来源错误")
    settings = doc["Settings"]
    env, seeds, jobs = settings["Environment"], index(settings["People"]), index(settings["Jobs"])
    goods = index(env["World"]["Goods"])
    names = sorted(seeds)
    require(2 <= len(names) <= 8, "人数不合规")
    persons = {m: Personal(seeds[m], env, jobs, goods) for m in names}
    meters, totals = {"role": Counter(), "dm": Counter()}, Counter()
    origin = at = env["StartHour"] * HOUR
    target = origin + doc["Minutes"] * MINUTE
    cash = env["Economy"]["EmployerFen"]
    baseline = cash + sum(p.cash for p in persons.values()) + (social.budget if social else 0)
    rows = {k: dict(Job=k, Window=None, Units=0, Total=0, Last="") for k in jobs}
    supplies = {k: dict(Id=k, Left=g["Count"], Site=g["Site"], Taken=0, Added=0, Returned=0, Spoiled=0, Last="")
                for k, g in goods.items()}
    for k, supply in supplies.items():
        given = sum(p.before[k]["Added"] for p in persons.values())
        require(0 <= given <= supply["Left"], "期初分配超过库存")
        supply.update(Taken=given, Left=supply["Left"] - given)
    working, using, budget_last = {}, {}, ""
    for n, part in enumerate(doc["Parts"], 1):
        label = f"第{n}批"
        run = part["Run"]
        now = ticks(run["Now"])
        logs, choices = defaultdict(list), {}
        event_at = at
        for item in run["Events"]:
            m, event = item["Member"], item["Event"]
            require(m in persons and event_at <= ticks(event["At"]) <= now, label + " 非本人事件或时间倒退")
            event_at = ticks(event["At"])
            logs[m].append(event)
            if event["Decision"]:
                require(event_at == at and m not in choices, label + " 同批多次决定或时刻不同")
                choices[m] = event["Decision"]
        require(run["Batches"] == 1 and 1 <= run["Turns"] == len(choices) and
                list(choices) == sorted(choices) and len(run["Events"]) <= run["Steps"] <= 1024 and
                at <= now <= target == ticks(run["Target"]) and
                (run["Stop"] == "TurnLimit" or run["Stop"] == "Horizon" and now == target and n == len(doc["Parts"])),
                label + " 公共时钟、成员顺序、边界或预算错误")
        totals["decisions"] += len(choices)
        totals["concurrent"] += int(len(choices) > 1)
        firm, commons = part["Employer"], part["Commons"]
        bids, sites = keyed(firm["Applicants"], names), keyed(commons["People"], names)
        data = keyed(part["People"], names)
        applicants, positions = arrivals(names, working, bids, at, label)
        shoppers, occupied = arrivals(names, using, sites, at, label)
        working, using = bids, sites

        # 每岗按本岗顺位和剩余名额形成候选。雇主只对仍有资金的队首发放整份工资保障。
        queues = {}
        for k, people in applicants.items():
            offered = line(names, people, settings["JobOffset"], rows[k]["Last"])
            if shift := jobs[k].get("Shift"):
                opening, closing = window(shift, at)
                require(at < closing, label + " 收班后接单")
                paid = rows[k]["Units"] if rows[k]["Window"] == opening else 0
                offered = offered[:max(0, shift["Limit"] - paid - positions[k])]
            if offered:
                queues[k] = offered
        free = cash - sum(jobs[k]["PayFen"] * q for k, q in positions.items())
        cursor, granted = budget_last, defaultdict(list)
        denied_for_cash = False
        # 先统计本岗容量内的申请，再区分共用资金不足与超出名额。全岗零获配也是真实落选。
        totals["seat_denied"] += sum(map(len, applicants.values())) - sum(map(len, queues.values()))
        while queues:
            heads = {people[0]: k for k, people in queues.items()}
            name = line(names, heads, settings["JobOffset"], cursor)[0]
            k = heads[name]
            if free < jobs[k]["PayFen"]:
                denied_for_cash = True
                totals["budget_denied"] += len(queues[k])
                del queues[k]
                continue
            free -= jobs[k]["PayFen"]
            cursor = queues[k].pop(0)
            granted[k].append(cursor)
            if not queues[k]:
                del queues[k]
        if denied_for_cash:
            budget_last = cursor
        for k, requests in applicants.items():
            result(requests, granted[k], totals, "job", label)
            if 0 < len(granted[k]) < len(requests):
                rows[k]["Last"] = granted[k][-1]

        for k, requests in shoppers.items():
            # 如果恰好只剩登记的一刻度，过期或关门会先结束本人参与，公共方不再分配。
            if expires(goods[k], origin, at) == at + 1:
                require(all(c["Phase"] == "Released" and c["Changed"] == at + 1 for c in requests.values()),
                        label + " 已到期的申请仍进入了分配")
                continue
            s = supplies[k]
            remaining = s["Left"] - occupied[k]
            got = []
            for m in line(names, requests, settings["SupplyOffset"], s["Last"]):
                units = requests[m]["Units"]
                require(persons[m].here == s["Site"], label + " 异地申请")
                if units <= remaining:
                    got.append(m)
                    remaining -= units
            result(requests, got, totals, "supply", label)
            if 0 < len(got) < len(requests):
                s["Last"] = got[-1]

        entries = social.advance(part, choices, logs, at, now, label) if social else {}
        moves = defaultdict(list)
        for m, person in persons.items():
            note = label + " " + m
            channels(data[m], choices.get(m), person.turns, meters, note)
            person.turns += int(m in choices)
            supply_claim = sites[m]["Claim"]
            if supply_claim["Key"]:
                check_availability(goods[supply_claim["Resource"]], supply_claim, origin, now, note)
            c = bids[m]["Claim"]
            wage, move = person.step(data[m], sites[m], c, logs[m], now - at, totals, note, entries.get(m, ()))
            if move:
                moves[move["Id"]].append(move)
            if wage:
                k = wage["Job"]
                cash -= jobs[k]["PayFen"]
                row = rows[k]
                row["Total"] += 1
                if shift := jobs[k].get("Shift"):
                    opening, _ = window(shift, c["At"])
                    row["Units"] = row["Units"] + 1 if opening == row["Window"] else 1
                    row["Window"] = opening
        require(cash == firm["Cash"] and firm["Last"] == budget_last and
                list(rows.values()) == firm["Payroll"] and
                cash + sum(p.cash + sum(p.merchants.values()) for p in persons.values()) +
                (social.budget if social else 0) == baseline,
                label + " 公共预算、已付班额或总资产错误")
        reserved = 0
        for k, j in jobs.items():
            active = [b["Claim"] for b in bids.values() if b["Claim"]["Phase"] == "Held" and b["Claim"]["Resource"] == k]
            reserved += len(active) * j["PayFen"]
            if shift := j.get("Shift"):
                opening, close = window(shift, now)
                used = rows[k]["Units"] if opening == rows[k]["Window"] else 0
                require(used + len(active) <= shift["Limit"] and
                        all(opening <= c["At"] <= now < close for c in active), label + " 超出班额或时段")
        require(0 <= reserved == firm["Reserved"] <= cash, label + " 资金超订")

        for k, g in goods.items():
            s = supplies[k]
            # 先按缺额计算边界补货，再记同刻交接。空位出现前已经过的周期不会补发。
            events = defaultdict(list)
            period = g["RefillMinutes"] * MINUTE
            if period:
                boundary = origin + ((at - origin) // period + 1) * period
                for when in range(boundary, now + 1, period):
                    events[when] = []
            expiry = origin + g["LifeMinutes"] * MINUTE
            if at < expiry <= now:
                events[expiry] = []
            for move in moves[k]:
                events[move["At"]].append(move)
            for when, batch in sorted(events.items()):
                require(at < when <= now, label + " 物件时间不连续")
                if expiry > origin and when >= expiry:
                    require(not batch, label + " 过期后交付")
                    s["Spoiled"] += s["Left"]
                    s["Left"] = 0
                if period and (when - origin) % period == 0 and s["Left"] < g["Count"]:
                    s["Added"] += 1
                    s["Left"] += 1
                    totals["restock"] += 1
                for move in batch:
                    qty = move["Units"]
                    if qty < 0:
                        require(not g.get("Price") and g["Portable"] and not s["Left"], label + " 无法交还该批物资")
                        s["Returned"] -= qty
                        s["Site"] = move["Site"]
                    else:
                        require(move["Site"] == s["Site"], label + " 出库地点不符")
                        s["Taken"] += qty
                    s["Left"] -= qty
            pending = sum(c["Units"] for x in sites.values() if (c := x["Claim"])["Phase"] == "Held"
                          and c["Resource"] == k)
            private = sum(p.before[k]["Added"] for p in persons.values())
            require(0 <= pending <= s["Left"] <= g["Count"] and
                    private + s["Left"] + s["Spoiled"] == g["Count"] + s["Added"], label + " 库存总量不守恒")
        require(index(commons["Supplies"]) == supplies, label + " 公共库存、交接或顺位不同")
        at = now

    require(dict(meters["role"]) == doc["Role"] and dict(meters["dm"]) == doc["Meaning"], "跨通道重复计量")
    require(totals["job_denied"] == totals["budget_denied"] + totals["seat_denied"], "落选数量与原因不一致")
    return totals


def supplied(actual, expected):
    """档案会补齐缺省值。每一个外部提供的初始条件都必须原样保留。"""
    if type(actual) is not type(expected):
        return False
    if isinstance(expected, dict):
        return all(k in actual and supplied(actual[k], v) for k, v in expected.items())
    if isinstance(expected, list):
        return len(actual) == len(expected) and all(supplied(a, b) for a, b in zip(actual, expected))
    return actual == expected


def publication(docs):
    """还原原始计步，逐段复算各通道累计用量，比对各份原始存档的规范化摘要。"""
    indexes = load(BASE / "scheduling.json")
    require([r["Group"] for r in indexes] == ["market", "jobs", "refill", "jobs-first", "refill-first", "river"],
            "缺少分段摘要或组别顺序有误")
    verified = 0
    for row in indexes:
        raw = deepcopy(docs[row["Group"]])
        seen = set()
        for delta in row["Changed"]:
            i, n = delta["Batch"], delta["OriginalSteps"]
            require(1 <= i <= len(raw["Parts"]) and i not in seen, "无效的调度计数索引")
            seen.add(i)
            run = raw["Parts"][i - 1]["Run"]
            require(0 < n - run["Steps"] < run["Turns"], "调度步数超过同批提交可能产生的差异")
            run["Steps"] = n
        totals = {"role": Counter(), "dm": Counter()}
        start = 0
        for item in [*row["Earlier"], dict(Batches=len(raw["Parts"]), OriginalDigest=row["OriginalDigest"])]:
            end = item["Batches"]
            require(start < end <= min(start + 12, len(raw["Parts"])), "接续时缺少完整的上段前缀")
            for part in raw["Parts"][start:end]:
                for person in part["People"]:
                    for call in person["Agent"]["Calls"]:
                        totals[call["Channel"]].update(call["Meter"])
            prefix = dict(raw, Parts=raw["Parts"][:end])
            for key, channel in (("Role", "role"), ("Meaning", "dm")):
                prefix[key] = {k: totals[channel][k] for k in raw[key]}
            body = json.dumps(prefix, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
            require(hashlib.sha256(body.encode()).hexdigest() == item["OriginalDigest"],
                    f"{row['Group']} 前 {end} 批未能还原为原始存档")
            verified += 1
            start = end
    require(verified == 21, "原始分段存档数量不符")
    print("Verified 21 original recordings including intermediate checkpoints.")


def extra_usage(docs):
    """失败段日志从恢复点计量。减去这一段保住的完整批次，再加单列的无效信封。"""
    gross = Counter()
    seen = set()
    for entry in load(BASE / "interruptions.json"):
        doc = docs[entry["Group"]]
        start, end = entry["Restored"], entry["Complete"]
        require(0 <= start <= end < len(doc["Parts"]) and entry["Segment"] not in seen,
                "失败段重复或范围不合法")
        seen.add(entry["Segment"])
        for key in ("SegmentUsage", "Incomplete", "InvalidEnvelope"):
            meter = entry[key]
            require(meter.keys() == doc["Role"].keys() and all(type(n) is int and n >= 0 for n in meter.values())
                    and meter["Total"] == meter["Prompt"] + meter["Completion"]
                    and meter["Hit"] + meter["Miss"] == meter["Prompt"]
                    and meter["Reported"] == meter["Calls"], "无效的失败段用量")
        residual = Counter(entry["SegmentUsage"])
        for part in doc["Parts"][start:end]:
            for person in part["People"]:
                for call in person["Agent"]["Calls"]:
                    residual.subtract(call["Meter"])
        require(dict(residual) == entry["Incomplete"] and residual["Calls"] > 0,
                "把已录制的前缀重复计量或漏记了失败请求")
        gross.update(residual)
        gross.update(entry["InvalidEnvelope"])
    return gross


def compare_starts(original, fresh, kind):
    """两次独立调用的首轮输入可比较。不能要求网络服务给出一模一样的回答。"""
    settings = deepcopy(original["Settings"])
    require(settings[kind] != fresh["Settings"][kind], "首轮顺位未变化")
    settings[kind] = fresh["Settings"][kind]
    require(settings == fresh["Settings"] and original["Minutes"] == fresh["Minutes"], "对照改变了多项条件")

    def first(doc):
        return {p["Member"]: (p["Agent"]["View"], p["Agent"]["Calls"][0]["InputHash"])
                for p in doc["Parts"][0]["People"]}
    require(first(original) == first(fresh), "未公开的首轮顺位泄漏到模型的初始观察中")


def contest(doc):
    for part in doc["Parts"]:
        by_time = defaultdict(list)
        for row in part["Employer"]["Applicants"]:
            c = row["Claim"]
            if c["Phase"] in {"Held", "Denied"}:
                by_time[(c["At"], c["Resource"], c["Units"])].append((row["Member"], c["Phase"]))
        for key, entries in by_time.items():
            if len({phase for _, phase in entries}) > 1:
                return key, [name for name, _ in entries], [name for name, phase in entries if phase == "Held"]
    raise ValueError("缺少实际同刻争岗的依据")


def counterexamples(folder, jobs, refill):
    """所有试验均去掉在线凭据。错误档必须在加载服务之前失败，不得向目标写入任何片段。"""
    bad, output = folder / "bad.json", folder / "continued.json"

    def check(text):
        bad.write_text(text, encoding="utf-8")
        run("--live", "--resume", bad, "--record", output, "--batches", 1, reject=True)
        require(not output.exists() and not list(folder.glob("continued*")), "错误前缀产生了新记录")

    for doc, change in (
        (jobs, lambda d: d["Parts"][0]["People"].reverse()),
        (jobs, lambda d: d["Parts"][0]["People"][0]["Agent"].update(Calls=d["Parts"][0]["People"][1]["Agent"]["Calls"])),
        (jobs, lambda d: d["Parts"][0]["People"][0]["Wallet"].update(Balance=9999)),
        (jobs, lambda d: d["Parts"][0]["Run"]["Events"][0].update(Member="observer")),
        (jobs, lambda d: d["Settings"]["People"][0].update(Persona="没有参加过的另一个人。")),
        (jobs, lambda d: d["Parts"][1]["Employer"].update(Reserved=0)),
        (jobs, lambda d: d["Parts"][0]["People"][0]["Agent"]["Calls"][0]["Wire"].update(ReplyHash="0" * 64)),
        (jobs, lambda d: d["Parts"][0]["People"][0]["Agent"]["Calls"][0].update(InputHash="0" * 64)),
        (refill, lambda d: d["Parts"][2]["Commons"]["People"][0]["Claim"].update(Key=77)),
        (refill, lambda d: d["Parts"][2]["Commons"]["Supplies"][0].update(Left=999)),
        (jobs, lambda d: d["Parts"][1]["Run"].update(Steps=d["Parts"][1]["Run"]["Steps"] + 1)),
        (refill, lambda d: d.update(Protocol=17)),
        (refill, lambda d: d["Parts"][0].pop("Employer")),
        (refill, lambda d: d["Parts"][1]["Run"].update(Unexpected=True)),
    ):
        candidate = deepcopy(doc)
        change(candidate)
        check(json.dumps(candidate, ensure_ascii=False))
    check('{"Protocol":16,' + json.dumps(jobs, ensure_ascii=False)[1:])
    run("--replay", bad, "--minutes", 10, reject=True)
    run("--live", "--record", output, "--batches", 13, reject=True)
    print("Rejected 15 altered prefixes and 2 inconsistent CLI requests before online access.")


def verify_experiments(docs, counts):
    publication(docs)
    for name, order in (("jobs", "JobOffset"), ("refill", "SupplyOffset")):
        compare_starts(docs[name], docs[name + "-first"], order)
    first, second = contest(docs["jobs"]), contest(docs["jobs-first"])
    require(first[:2] == second[:2] and first[2] != second[2] and
            len(first[1]) == 3 and len(first[2]) == len(second[2]) == 1,
            "同一名额、时刻和实际申请人的对照不足")
    for tag in ("jobs", "jobs-first"):
        require(counts[tag]["job_denied"] >= 2 and counts[tag]["wages"], "缺少实际落选或工资")
        key, _, accepted = contest(docs[tag])
        payroll = keyed(docs[tag]["Parts"][-1]["People"], sorted(p["Id"] for p in docs[tag]["Settings"]["People"]))
        require([m for m, p in payroll.items() if any(w["Job"] == key[1] for w in p["Wallet"]["Recent"])] == accepted,
                "争岗者和最后的工资受益人不同")
    require(counts["jobs"]["paid_buy"] and counts["refill"]["insufficient"], "缺少支付和拒付的对照")
    require(counts["refill"]["supply_contests"] and counts["refill"]["taken_consume"] and
            counts["refill"]["restock"], "缺少实物竞争、摄入与补给证据")
    require(counts["refill-first"]["paid_ride"], "缺少共同时钟中的交通交易")
    require(counts["river"]["seat_denied"] >= 2 and counts["river"]["budget_denied"] >= 1
            and counts["river"]["wages"] and counts["river"]["insufficient"], "缺少跨岗位竞争或资金兑现")
    require(docs["river"]["Protocol"] == 17 and len(docs["river"]["Settings"]["People"]) == 4, "缺少新协议实测")


def main():
    docs, counts = {}, {}
    totals = Counter()
    for key in ("market", "jobs", "refill", "jobs-first", "refill-first", "river"):
        path = BASE / (key + ".json")
        doc = docs[key] = load(path)
        if not key.endswith("-first"):
            sample = "commons" if key == "market" else "commons-" + key
            settings = load(ROOT / "samples/Avls.MindLab/Environments" / (sample + ".json"))
            require(supplied(doc["Settings"], settings), key + " 示例条件与实测不一致")
        counts[key] = audit(doc)
        for k in ("Role", "Meaning"):
            totals.update(doc[k])
        for args in ([], ["--reverse"]):
            run("--replay", path, *args)
        print(key, len(doc["Parts"]), "batches", dict(counts[key]))
    verify_experiments(docs, counts)
    extra = extra_usage(docs)
    with TemporaryDirectory() as tmp:
        counterexamples(Path(tmp), docs["jobs"], docs["refill"])
    print("Complete prefixes only", dict(totals))
    print("Additional incomplete requests", dict(extra))
    print("Total metered", dict(totals + extra))
    print("Private decisions, shared allocations, payroll, supply, body and reversed replay passed offline.")


if __name__ == "__main__":
    main()
