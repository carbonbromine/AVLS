"""在共同世界的基础上独立复算在场、会话方向、印象来源、双边协议与交割，并用新实例重放。"""
from collections import Counter, defaultdict
from copy import deepcopy
from decimal import Decimal
import re
from itertools import combinations
import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_community import BASE as COMMONS, SECOND, audit, index, keyed, load, require, run, supplied, ticks

BASE = COMMONS.parent / "society"
SETTINGS = Path(__file__).resolve().parents[1] / "samples" / "Avls.MindLab" / "Environments"
CHANGE = {"增加": 1, "降低": -1, "不变": 0}


def chars(s):
    return len(s.encode("utf-16-le")) // 2


class Society:
    """不读 .NET 的内部状态。用时间序列重建所有已同意的条款与双方各自能提供的依据。"""

    def __init__(self, doc):
        settings = doc["Settings"]
        self.rules = settings["Society"]
        self.names = sorted(index(settings["People"]))
        self.faces = {p["Member"]: p for p in self.rules["Faces"]}
        self.jobs = index(self.rules["Orders"])
        self.goods = index(settings["Environment"]["World"]["Goods"])
        self.done = Counter()
        self.traded = Counter()
        self.delivered = Counter()
        self.introduced = set()
        self.open = {}
        self.log = []
        self.budget = sum(o["Count"] * o["RewardFen"] for o in self.jobs.values())
        self.personal = {m: dict(Paid=0, Sold=0, Shares=0) for m in self.names}
        self.started = {}
        self.posts = set()
        self.utterance = {}
        self.origins = {}
        self.voices = {}
        self.visits = Counter()
        self.present = set()
        self.history = defaultdict(list)
        self.beliefs = defaultdict(dict)
        self.count = Counter()
        self.topic = {(m, n): "person_" + str(i) for m in self.names
                      for i, n in enumerate(other for other in self.names if other != m)}

    def opinions(self, m, data, decision, at, label):
        """个人判断来自本次主动工具，不自动继承他人评价，更新依据不能是同批决定之后的事件。"""
        before = self.beliefs[m]
        seen = {}
        require(len(data["Opinions"]) <= len(self.names) - 1, label)
        edits = [json.loads(tool["Arguments"]) for c in data["Agent"]["Calls"] if c["Channel"] == "role"
                 for tool in c["Tools"] if tool["Name"] == "arrange"]
        proposed = edits[-1].get("impression") if edits else None
        changes = 0
        for opinion in data["Opinions"]:
            topic = opinion["Topic"]
            require(opinion["Source"] == "social" and topic not in seen, label + " 个人线索重名")
            seen[topic] = opinion
            old = before.get(topic, dict(Count=0, Recent=[], Trust=0, Warmth=0))
            if old == opinion:
                continue
            changes += 1
            latest = opinion["Recent"][-1]
            peer, = (p for p in self.names if p != m and self.topic[m, p] == topic)
            observed = [x for x in self.history[m, peer] if x["Weight"]]
            require(observed and decision and proposed and latest["Turn"] == decision["Turn"] and
                    latest["At"] == at and opinion["Recent"] == old["Recent"][-3:] + [latest] and
                    opinion["Count"] == old["Count"] + 1 and
                    (not old["Recent"] or old["Recent"][-1]["Number"] < latest["Number"]),
                    label + " 不能评价未见、重放或未来的经历")
            source = observed[-1]
            weight = source["Weight"]
            require(source["Number"] == latest["Number"] and source["At"] <= at and
                    source["Text"] == latest["Basis"] and source["Text"] in decision["Experience"] and
                    weight == latest["Weight"] and data["Agent"]["View"]["Person"] == proposed["about"] and
                    latest["Judgment"] == dict(About=proposed["about"], View=proposed["view"],
                                              Trust=CHANGE[proposed["trust"]], Warmth=CHANGE[proposed["warmth"]]),
                    label + " 评价没有真实注意依据或与本人提交不符")
            for field in ("Trust", "Warmth"):
                value = old[field] + latest["Judgment"][field] * weight
                require(opinion[field] == min(12, max(-12, value)), label + " 评价增量不符")
            self.count["judgments"] += 1
            self.count["verified_judgments"] += int(weight == 3)
        require(before.keys() <= seen.keys() and changes == bool(proposed), label + " 改写了他人的看法")
        self.beliefs[m] = seen

    def note(self, e, people, label):
        x, y = e["From"], e["To"]
        words = []
        for m, peer in ((x, y), (y, x)):
            contact, = (q for q in people[m]["Contacts"] if q["Topic"] == self.topic[m, peer])
            row, = (r for r in contact["Recent"] if r["Number"] == e["Number"])
            kind = e["Kind"]
            weight = (3 if kind in ("Traded", "Completed") else
                      1 if kind in ("Separated", "Expired", "Unsettled", "Unavailable") else
                      0 if x == m else 2 if kind in ("Quit", "Contributed") else 1)
            require(row["Weight"] == weight and row["Kind"] == kind and row["At"] == e["At"] and
                    row["Mine"] == (x == m) and row["Words"] in row["Text"], label + " 双方经历或证据方向错误")
            self.history[m, peer].append(row)
            words.append(row["Words"])
        require(words[0] == words[1] and chars(words[0]) == e["Characters"] <= 96, label + " 对话被改写")
        if e["Key"]:
            original = self.voices[x, e["Key"]]
            quote = re.search(r"「([^「」]+)」|“([^“”]+)”", original)
            said = (quote[1] or quote[2]).strip() if quote else ""
            if not quote and (match := re.search(r"(?<![0-9])[：:](.+)$", original)):
                said = match[1].strip()
            t = e["Offer"]
            if e["Kind"] == "Countered" or e["Kind"] == "Offered" and t["SecondFen"] < 0:
                require(not words[0] and re.fullmatch(r"[0-9]+(?:\.[0-9]{1,2})?元?", said),
                        label + " 不能从混合叙述猜测数额")
                amount = int(Decimal(said.removesuffix("元")) * 100)
                require(amount == (t["FirstFen"] if t["SecondFen"] < 0 or t["First"] == x else t["SecondFen"])
                        and 0 < amount <= 10000000, label + " 条款与本人报数不符")
                self.count["amounts"] += 1
            else:
                require(said == words[0], label + " 转述的内容不是同一人该次亲自说的原话")
        if words[0]:
            self.count["utterances"] += 1

    def account(self, event, records, label):
        """先从最后一版双方条款重建两份签收，不能用钱包差额倒推成交。"""
        n, t, site, at = event["Number"], event["Offer"], event["Site"], event["At"]
        x, y = event["From"], event["To"]
        first, asset = t["First"], t["Asset"]
        second, = {x, y} - {first}
        joint = event["Kind"] == "Completed"
        a = dict(Number=n, Agreement=t["Number"], Member=first, Peer=second, Site=site,
                 Asset=asset, Units=0 if joint else -1, Fen=t["FirstFen"], At=at)
        b = dict(a, Member=second, Peer=first, Units=-a["Units"], Fen=t["SecondFen"])
        require(event["First"] == a and event["Second"] == b, label + " 交易双方或签收丢失")
        pair = tuple(sorted([x, y]))
        if joint:
            job = self.jobs[asset]
            require(t["Accepted"] and job["Site"] == site and t["FirstKey"] > 0 and t["SecondKey"] > 0 and
                    a["Fen"] + b["Fen"] == job["RewardFen"], label + " 虚构合作交付")
            self.done[asset] += 1
            self.delivered[pair] += 1
            self.budget -= job["RewardFen"]
        else:
            g = self.goods[asset]
            require(not t["Accepted"] and t["Author"] == y and a["Fen"] == -b["Fen"] > 0 and
                    g["Portable"] and g.get("Price"), label + " 缺少产权、同意或一方费用")
            self.traded[pair] += 1
        for entry in (a, b):
            m = entry["Member"]
            field = "Shares" if joint else "Paid" if entry["Units"] == 1 else "Sold"
            self.personal[m][field] += abs(entry["Fen"])
            records[m].append(entry)

    def negotiate(self, e, records, label):
        kind, x, y, t = e["Kind"], e["From"], e["To"], e["Offer"]
        pair = tuple(sorted((x, y)))
        prior = self.open.get(pair)
        if kind in ("Introduced", "Spoke"):
            require(t is None and e["Characters"] > 0, label + " 闲谈凭空产生协议")
            if kind == "Introduced":
                require((x, y) not in self.introduced, label + " 重复学习姓名")
                self.introduced.add((x, y))
            return
        require((x, y) in self.introduced and (y, x) in self.introduced, label + " 尚未相识")
        if kind in ("Offered", "Countered"):
            require(t["Number"] == e["Number"] and not t["Accepted"] and t["Author"] == x and
                    t["FirstKey"] == t["SecondKey"] == 0 and t["FirstFen"] > 0 and
                    t["Until"] == e["At"] + self.rules["OfferSeconds"] * SECOND, label + " 报价的版本或期限错误")
            if t["SecondFen"] < 0:
                require(t["FirstFen"] == -t["SecondFen"] and self.goods[t["Asset"]]["Portable"], label)
            else:
                job = self.jobs[t["Asset"]]
                require(t["SecondFen"] > 0 and t["FirstFen"] + t["SecondFen"] == job["RewardFen"] and
                        job["Site"] == e["Site"], label + " 委托出价不可行")
            if kind == "Offered":
                require(prior is None and (t["First"] == x or t["SecondFen"] < 0 and t["First"] == y), label + " 未关闭的条款被替换")
            else:
                require(prior and prior["Author"] == y and not prior["Accepted"] and e["At"] < prior["Until"] and
                        t["Asset"] == prior["Asset"] and t["First"] == prior["First"] and
                        t["FirstFen"] != prior["FirstFen"], label + " 未经对方的还价")
            self.open[pair] = t
            return
        require(prior and (e["At"] < prior["Until"] or kind in ("Expired", "Separated")), label + " 旧约失效")
        if kind == "Accepted":
            require(prior["Author"] == y and prior["SecondFen"] > 0 and not prior["Accepted"] and
                    t == dict(prior, Accepted=True, Until=e["At"] + self.rules["WorkSeconds"] * SECOND),
                    label + " 接受变更了内容或提案者自行同意")
            self.open[pair] = t
            return
        if kind in ("Contributed", "Completed") or kind == "Unsettled" and prior["Accepted"]:
            field = "FirstKey" if x == t["First"] else "SecondKey"
            require(prior["Accepted"] and prior[field] == 0 and t == dict(prior, **{field: e["Key"]}) and
                    e["Effort"] == self.jobs[t["Asset"]]["Seconds"] * SECOND, label + " 合作出力不足或重复")
            if kind == "Contributed":
                require(min(t["FirstKey"], t["SecondKey"]) == 0, label)
                self.open[pair] = t
                return
        else:
            require(t == prior, label + " 未授权的条件变动")
        if kind in ("Completed", "Traded"):
            self.account(e, records, label)
        elif kind == "Expired":
            require(e["At"] == t["Until"], label + " 到期时刻不符")
        elif kind in ("Decline", "Withdraw"):
            require(not t["Accepted"] and (kind == "Withdraw") == (t["Author"] == x), label + " 他人代为撤回")
        else:
            require(kind in ("Unavailable", "Unsettled", "Quit", "Separated"), label + " 未知双边事件")
        del self.open[pair]

    def advance(self, part, choices, logs, at, now, label):
        public = part["Encounters"]
        people = keyed(part["People"], self.names)
        records = defaultdict(list)
        for m, person in people.items():
            selection = choices.get(m)
            if selection:
                self.utterance[m, selection["Turn"]] = selection["Intention"]
                require(not any(x in selection["Experience"] for x in
                                ("encounters.", "social.", "person_", "FirstFen", "Warmth", "OfferSeconds")),
                        label + " 泄漏内部身份或协议字段")
                if selection["Verifying"]:
                    self.count["confirmations"] += 1
            self.opinions(m, person, selection, at, label)
            for row in logs[m]:
                r = row["Latest"]
                if r["Stage"] == "Admitted" and row.get("Decision"):
                    turn = r["Turn"]
                    # 表态与本人复核是相邻的两次输入，原话只能来自这一次实际接纳的决定。
                    if self.utterance[m, turn].removesuffix("。") == "确认这样做":
                        require(selection["Verifying"] and (m, turn - 1) in self.utterance, label + " 无核对窗口")
                        turn -= 1
                    self.origins[m, r["ActivityId"]] = self.utterance[m, turn]
                if r["Stage"] == "Running" and r["OperationKey"]:
                    key = (m, r["OperationKey"])
                    self.started.setdefault(key, (r["Action"], ticks(row["At"])))
                    if r["Action"] in ("speak", "respond", "teamwork"):
                        self.voices.setdefault(key, self.origins[m, r["ActivityId"]])
        for e in public["Recent"]:
            if e["Number"] <= len(self.log):
                continue
            x, y = e["From"], e["To"]
            require(x != y and x in people and y in people and at < e["At"] <= now and
                    e["Number"] == len(self.log) + 1 and "Words" not in e, label + " 事件时刻、序号或成员错误")
            kind = e["Kind"]
            if kind not in ("Expired", "Separated"):
                key = x, e["Key"]
                require(key not in self.posts and key in self.started and e["Effort"] > 0, label + " 复用他人会话")
                self.posts.add(key)
                action, began = self.started[key]
                require(e["At"] >= began + e["Effort"] and e["Site"] != "enroute" and
                        any(ticks(ev["At"]) == e["At"] and ev["Latest"]["Action"] == action and
                            ev["Latest"]["OperationKey"] == e["Key"] and
                            ev["Latest"]["Stage"] in (("Declined", "Interrupted") if
                                kind in ("Unsettled", "Unavailable") else ("Completed",)) for ev in logs[x]),
                        label + " 双边事件与实际活动终态不符")
                if kind in ("Spoke", "Introduced"):
                    require(action == "speak" and e["Effort"] ==
                            ((5 if kind == "Introduced" else 3) + (e["Characters"] + 3) // 4) * SECOND, label)
                if kind in ("Contributed", "Completed"):
                    require(action == "teamwork", label + " 非工作动作领取报酬")
                elif kind not in ("Spoke", "Introduced"):
                    terms = e["Offer"]
                    quoting = kind == "Countered" or kind == "Offered" and terms["SecondFen"] < 0
                    if action == "teamwork":
                        require(kind == "Unsettled" and terms["Accepted"], label + " 工作没有对应的委托")
                    else:
                        base = 7 if kind == "Offered" and not quoting else 6
                        require(action == ("speak" if quoting else "respond") and
                                e["Effort"] == (base + (e["Characters"] + 3) // 4) * SECOND,
                                label + " 出价、回应或附言没有实际用时")
            else:
                require(e["Key"] == e["Effort"] == 0 and e["Offer"], label + " 自然失效不应有活动")
            if kind not in ("Completed", "Traded"):
                require(e["First"] is None and e["Second"] is None, label + " 未成交却出现凭证")
            self.negotiate(e, records, label)
            self.note(e, people, label)
            self.log.append(e)
            self.count[kind] += 1
        require(public["High"] == len(self.log) and public["Recent"] == self.log[-36:], label + " 公共记录被重写")
        pairs = {(p["A"], p["B"]): p for p in public["Pairs"]}
        require(list(pairs) == list(combinations(self.names, 2)), label + " 人对不全")
        for (x, y), p in pairs.items():
            together = (people[x]["World"]["Here"] == people[y]["World"]["Here"] != "enroute" and
                        not people[x]["Vitals"]["SleepLeft"] and not people[y]["Vitals"]["SleepLeft"])
            if together:
                self.visits[x, y] += int((x, y) not in self.present)
                self.present.add((x, y))
            else:
                self.present.discard((x, y))
            require(p["Visits"] == self.visits[x, y] and p["Session"] == (self.visits[x, y] if together else 0)
                    and (together or not p["Offer"]), label + " 相遇或提案离开了现场")
            require(p["Offer"] == self.open.get((x, y)) and p["ToldA"] == ((x, y) in self.introduced) and
                    p["ToldB"] == ((y, x) in self.introduced) and p["Trades"] == self.traded[x, y] and
                    p["Jobs"] == self.delivered[x, y], label + " 双边约定、认识或成交数错误")
        for m, person in people.items():
            require(person["Wallet"]["Peers"] == self.personal[m], label + " 私人交易账不符")
            contacts = {c["Topic"]: c for c in person["Contacts"]}
            expected = {}
            for peer in self.names:
                if peer == m:
                    continue
                p = pairs[tuple(sorted((m, peer)))]
                if not p["Visits"]:
                    continue
                topic = self.topic[m, peer]
                history = self.history[m, peer]
                named = (peer, m) in self.introduced
                expected[topic] = dict(Topic=topic, Name=self.faces[peer]["Name" if named else "Appearance"],
                                       Named=named, Introduced=(m, peer) in self.introduced, Here=p["Session"] > 0,
                                       Visits=p["Visits"], Heard=sum(bool(r["Words"]) and not r["Mine"] for r in history),
                                       Sent=sum(bool(r["Words"]) and r["Mine"] for r in history),
                                       Trades=p["Trades"], Jobs=p["Jobs"], Recent=history[-8:])
            require(len(contacts) == len(person["Contacts"]) and expected == contacts, label + " 私聊、姓名或知情人错误")
        require([row["Id"] for row in public["Orders"]] == sorted(self.jobs), label + " 委托种类不齐")
        active = [m for pair, t in self.open.items() if t["Accepted"] for m in pair]
        require(len(set(active)) == len(active), label + " 一人同时占用两份合作委托")
        for book in public["Orders"]:
            k = book["Id"]
            j = self.jobs[k]
            held = sum(t["Accepted"] and t["Asset"] == k for t in self.open.values())
            require(book["Done"] == self.done[k] and book["Held"] == held and held + self.done[k] <= j["Count"] and
                    book["RemainingFen"] == (j["Count"] - self.done[k]) * j["RewardFen"], label + " 委托金重复支出")
        require(sum(b["RemainingFen"] for b in public["Orders"]) == self.budget, label + " 委托金不守恒")
        return records


def verify(doc):
    checked = Society(doc)
    total = audit(doc, checked)
    return total + checked.count


CHANNELS = {"role": "Role", "dm": "Meaning"}
FIELDS = {"Calls", "Reported", "Prompt", "Completion", "Total", "Hit", "Miss"}


def check_meter(row):
    require(set(row) == FIELDS and all(type(v) is int and v >= 0 for v in row.values()) and
            row["Prompt"] + row["Completion"] == row["Total"] and
            row["Prompt"] == row["Hit"] + row["Miss"] and row["Reported"] == row["Calls"],
            "通道用量或缓存拆分不符")


def digest(doc):
    encoded = json.dumps(doc, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode()
    return hashlib.sha256(encoded).hexdigest()


def usage(parts, channel, member=None):
    result = Counter(dict.fromkeys(FIELDS, 0))
    for part in parts:
        for person in part["People"]:
            if member is not None and person["Member"] != member:
                continue
            for call in person["Agent"]["Calls"]:
                if call["Channel"] == channel:
                    result.update(call["Meter"])
    return result


def publication(docs):
    """每个前缀均从最终完整记录截取重建，校对分段指纹，不重复累计续跑的旧令牌。"""
    rows = load(BASE / "segments.json")
    require([x["Group"] for x in rows] == list(docs), "缺少实验或出现同名组")
    counted = Counter()
    for row in rows:
        key = row["Group"]
        setting = "ferry" if key == "crossing" else key
        source = load(SETTINGS / ("society-" + setting + ".json"))
        record = docs[key]
        require(row["Setting"] == setting and supplied(record["Settings"], source), key + " 环境与原配置不同")
        prefix = dict(record)
        last = 0
        for segment in row["Segments"]:
            n = segment["Through"]
            require(last < n <= min(len(record["Parts"]), last + 12), key + " 续接批次不连续")
            prefix["Parts"] = record["Parts"][:n]
            for channel, field in CHANNELS.items():
                prefix[field] = usage(prefix["Parts"], channel)
            require(digest(prefix) == segment["Digest"], key + " 前缀指纹错误")
            last = n
        require(row["Through"] == last == len(record["Parts"]) and row["Digest"] == digest(record) and
                row["Decisions"] == sum(p["Run"]["Turns"] for p in record["Parts"]), key + " 记录未覆盖全部决定")
        for channel, field in CHANNELS.items():
            require(row[channel] == record[field], key + " 计量与整档不同")
            counted.update(row[channel])
    return counted


def extra_usage(docs):
    """失败段计量包含该段已经落盘的批次。逐人逐通道减去这些批次，只算未完成调用。"""
    issues = load(BASE / "interruptions.json")
    require(len(issues) == len({s["Segment"] for s in issues}) and issues, "中断清单重复或缺失")
    total = Counter()
    for failure in issues:
        record = docs[failure["Group"]]
        start, end = failure["Before"], failure["Through"]
        require(0 <= start <= end < len(record["Parts"]) and failure["Reason"] == "Incomplete InvalidReply" and
                set(failure["Measured"]) == set(index(record["Settings"]["People"])), "中断位置或参与者不符")
        for m, meters in failure["Measured"].items():
            for channel in CHANNELS:
                values = meters[channel]
                check_meter(values)
                delta = Counter(values)
                # 使用原地减法保留负数，确保漏记或错误分段不会被 Counter 丢弃。
                delta.subtract(usage(record["Parts"][start:end], channel, m))
                check_meter(delta)
                total.update(delta)
    return total


def trials(docs):
    """旧原型缺少最终语义，不用它证明当前能力。保留逐调用缓存与消耗，分叉只算新批次。"""
    rows = load(BASE / "pilots.json")
    require([r["Trial"] for r in rows] == ["yard-a", "yard-c", "fair-e", "stalls-3", "ferry-1"], "试跑来源不齐")
    total = Counter()
    for row in rows:
        skip = row["Skipped"]
        require(skip == (24 if row["Trial"] == "stalls-3" else 0) and
                re.fullmatch("[a-f0-9]{64}", row["Digest"]), "试跑起点或原始指纹无效")
        if skip:
            require(skip in [s["Through"] for s in next(r for r in load(BASE / "segments.json")
                                                       if r["Group"] == "stalls")["Segments"]]
                    and len(docs["stalls"]["Parts"]) > skip, "找不到分支起点")
        meters = {channel: Counter() for channel in CHANNELS}
        turns = set()
        for batch, who, channel, hit, miss, output in row["Calls"]:
            require(skip < batch <= row["Through"] and who and channel in meters and
                    all(type(n) is int and n >= 0 for n in (hit, miss, output)), "试跑数据不完整")
            meters[channel].update(Calls=1, Reported=1, Hit=hit, Miss=miss, Prompt=hit + miss,
                                   Completion=output, Total=hit + miss + output)
            if channel == "role":
                turns.add((batch, who))
        require(len(turns) == row["Decisions"], "试跑表态数不符")
        for ch in CHANNELS:
            check_meter(row[ch])
            require(row[ch] == meters[ch], "试跑用量不符")
            total.update(row[ch])
    return total


def examine(docs, outcomes):
    """只为已发布的观察做声明，允许新增世界走出完全不同的轨迹。"""
    for key in ("yard", "fair"):
        book = docs[key]["Parts"][-1]["Encounters"]["Orders"]
        require(outcomes[key]["Completed"] and outcomes[key]["verified_judgments"] and
                sum(x["Done"] for x in book) == outcomes[key]["Completed"], key + " 没有共同履约后的本人判断")
    fair = docs["fair"]["Parts"][-1]
    require(len(fair["People"]) >= 3 and any(len(p["Opinions"]) >= 2 for p in fair["People"]) and
            any(p["Visits"] > 1 for p in fair["Encounters"]["Pairs"]), "未见三人重逢与印象分离")
    for key in ("ferry", "tide"):
        data = docs[key]
        ending = data["Parts"][-1]
        sale, = (e for e in ending["Encounters"]["Recent"] if e["Kind"] == "Traded")
        buyer = sale["Second"]["Member"]
        person, = (x for x in ending["People"] if x["Member"] == buyer)
        item = sale["Second"]["Asset"]
        stock = index(person["Habitat"]["Stocks"])[item]
        require(stock["Used"] == 1 and person["Body"]["State"]["IngestedEnergy"] ==
                index(data["Settings"]["Environment"]["World"]["Goods"])[item]["Energy"] > 0,
                key + " 交易后缺少实际使用与摄入")
    first, other = deepcopy(docs["ferry"]["Settings"]), docs["tide"]["Settings"]
    first["People"][1]["OpeningFen"] = other["People"][1]["OpeningFen"]
    require(first == other and docs["ferry"]["Settings"] != other, "两组渡口条件差异超出期初余额")
    require(outcomes["stalls"]["utterances"] and not outcomes["stalls"]["Traded"] and
            outcomes["crossing"]["Introduced"] == 1 and not outcomes["crossing"]["Traded"],
            "未保留口头协商和错过相识的分支")


def counterexamples(folder, docs):
    """从真实前缀各复制一次，只改一处。清除进程凭据后核对拒绝早于服务接入。"""
    bad, target = folder / "bad.json", folder / "restarted.json"

    def payment(doc, kind):
        return next(e for p in doc["Parts"] for e in p["Encounters"]["Recent"] if e["Kind"] == kind)

    def opinion(doc):
        return next(o for p in doc["Parts"] for m in p["People"] for o in m["Opinions"])

    def first_words(doc):
        return next(r for p in doc["Parts"] for m in p["People"] for c in m["Contacts"] for r in c["Recent"] if r["Words"])

    tweaks = [
        ("yard", lambda d: d.update(Protocol=17)),
        ("yard", lambda d: d["Settings"].pop("Society")),
        ("yard", lambda d: d["Settings"]["Society"]["Faces"][0].update(Name="别名")),
        ("yard", lambda d: d["Parts"][0]["Encounters"]["Pairs"][0].update(Visits=91)),
        ("yard", lambda d: first_words(d).update(Words="改写后的原话")),
        ("yard", lambda d: opinion(d).update(Trust=11)),
        ("yard", lambda d: opinion(d)["Recent"][-1].update(Basis="未经本人注意的事")),
        ("yard", lambda d: payment(d, "Accepted")["Offer"].update(Author="observer")),
        ("yard", lambda d: payment(d, "Completed")["Offer"].update(FirstKey=0)),
        ("yard", lambda d: payment(d, "Contributed").update(Effort=1)),
        ("ferry", lambda d: payment(d, "Traded")["Second"].update(Units=0)),
        ("ferry", lambda d: payment(d, "Traded")["First"].update(Fen=10000)),
        ("ferry", lambda d: d["Settings"]["People"][0]["OpeningBag"][0].update(Units=3)),
        ("ferry", lambda d: d["Parts"][0]["People"][0]["Wallet"]["Peers"].update(Shares=1)),
        ("ferry", lambda d: d["Parts"][0]["People"][0]["Agent"]["Calls"][0].update(InputHash="F" * 64)),
    ]
    for group, change in tweaks:
        candidate = deepcopy(docs[group])
        change(candidate)
        require(candidate != docs[group], "负例没有实际改动")
        bad.write_text(json.dumps(candidate, ensure_ascii=False), encoding="utf-8")
        run("--live", "--resume", bad, "--record", target, "--batches", 1, reject=True)
        require(not list(folder.glob("restarted*")), "拒绝的前缀不能出现可续接输出")
    print(f"Rejected {len(tweaks)} altered prefixes before online access.")


def main():
    names = ("yard", "ferry", "tide", "crossing", "stalls", "fair")
    docs = {name: load(BASE / (name + ".json")) for name in names}
    outcomes = {k: verify(d) for k, d in docs.items()}
    require(all(d["Protocol"] == 18 for d in docs.values()), "不是同一代社会记录")
    examine(docs, outcomes)
    primary, extra, previous = publication(docs), extra_usage(docs), trials(docs)
    for group in docs:
        path = BASE / (group + ".json")
        run("--replay", path)
        run("--replay", path, "--reverse")
        print(group, dict(outcomes[group]), flush=True)
    with TemporaryDirectory() as folder:
        counterexamples(Path(folder), docs)
    print("All social outcomes", dict(sum(outcomes.values(), Counter())))
    print("Accepted", dict(primary))
    print("Incomplete segments only", dict(extra))
    print("Earlier prototypes only", dict(previous))
    print("All metered", dict(primary + extra + previous))
    print("Verified encounters, private evidence, prices, time, paired payment and independent replay offline.")


if __name__ == "__main__":
    main()
