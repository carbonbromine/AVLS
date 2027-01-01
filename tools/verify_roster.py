"""独立复算第十五版到岗与交通记录，再用原模型响应逐轮离线重演。"""
from collections import Counter
from copy import deepcopy
import json
from pathlib import Path
from tempfile import TemporaryDirectory

from verify_economy import DATA, HOUR, Ledger, MINUTE, ROOT, SECOND, audit, load, require, run, ticks

BASE = DATA / "roster"
ENVS = ROOT / "samples/Avls.MindLab/Environments"
DAY = 24 * HOUR


def service_window(link, now):
    # 枚举今天和明天，不依赖 C# 的预测边界或已记录的车次。
    service = link["Service"]
    start = now // DAY * DAY
    dep = min(day + m * MINUTE for day in (start, start + DAY)
              for m in service["Minutes"] if day + m * MINUTE > now)
    return dep - service.get("BoardingMinutes", 3) * MINUTE, dep


def trip_times(link, now):
    opening, dep = service_window(link, now) if "Service" in link else (now, now)
    return opening, dep, dep + link["Minutes"] * MINUTE


def route(link):
    return "fare_" + link["Fare"]["Code"] if "Fare" in link else link["Destination"]


def clock(at):
    minutes, second = divmod(at // SECOND, 60)
    hour, minute = divmod(minutes, 60)
    day, hour = divmod(hour, 24)
    return f"我看到的时间是第{day + 1}天 {hour:02}:{minute:02}:{second:02}。"


class RosterLedger(Ledger):
    protocols = (15,)

    def __init__(self, record):
        super().__init__(record)
        self.links = {(link["Origin"], route(link)): link for link in self.env["Links"]}
        self.shift_jobs = {k: j for k, j in self.jobs.items() if "Shift" in j}
        require(len(self.links) == len(self.env["Links"]) and
                (self.shift_jobs or any("Service" in link for link in self.links.values())), "未装配班表或线路重复")
        self.rows = {k: dict(Job=k, Window=None, Units=0, Total=0, Last=None) for k in self.shift_jobs}
        self.on_site, self.waiting = set(), {}
        self.trip = None
        self.at = ticks(record["Start"])

    def arrival(self, link, at):
        opening, departure, due = trip_times(link, at)
        return due if opening <= at <= departure else None

    def travel(self, part, origin, new, receipt, where):
        log = part["Transit"]["Latest"]
        now = ticks(part["Run"]["Now"])
        used = set()
        for event in part["Run"]["Events"]:
            latest, at = event["Latest"], ticks(event["At"])
            action, stage, key = (latest[k] for k in ("Action", "Stage", "OperationKey"))
            pulse = (event.get("Watch") or {}).get("Pulse")
            if action not in {"ride", "waitride"} or not key:
                continue
            if action == "waitride":
                if key in new and key not in self.waiting:
                    start = self.started[key][1]
                    self.waiting[key] = {service_window(l, start)[0] for l in self.links.values()
                                         if l["Origin"] == origin and "Service" in l and service_window(l, start)[0] > start}
                    require(self.waiting[key] and stage == "Running", where + " 无候车条件")
                if stage in ("Running", "Completed", "Continued"):
                    require(origin == self.here and receipt is None and key in self.waiting, where + " 候车时扣费或离站")
                    if pulse and pulse["OperationKey"] == key:
                        self.waiting[key].intersection_update({self.started[key][1] + pulse["Expected"]})
                        require(self.waiting[key] and not pulse["Passive"], where + " 候车目标改变")
                    if stage == "Completed":
                        require(at in self.waiting.pop(key), where + " 候车未在开放时结束")
                continue
            if stage == "Declined" and receipt:
                _, link, _ = self.catalog[receipt["Price"]["Code"]]
                require(not receipt["Paid"] and "Fare" in link and self.arrival(link, at) is not None,
                        where + " 未到登乘时间就收款")
            if stage == "Accepted" and key in new and key not in used:
                require(log and (not self.trip or self.trip["ArrivedAt"] is not None), where + " 有重叠或无凭据的行程")
                used.add(key)
                link = self.links.get((origin, log["Route"]))
                require(link and self.started[key] == ("ride", at), where + " 原线路或登乘时刻不一致")
                opening, dep, due = trip_times(link, at)
                require(opening <= at and (at < dep if "Service" in link else at == dep), where + " 登乘时刻越界")
                if "Fare" in link:
                    require(receipt and receipt["Price"] == link["Fare"] and receipt["Paid"] and
                            receipt["OperationKey"] == key and receipt["At"] == at, where + " 行程与本张车票未绑定")
                else:
                    require(receipt is None, where + " 免费行程扣费")
                if "Service" in link:
                    self.actions["scheduled"] += 1
                self.trip = dict(OperationKey=key, Origin=origin, Destination=link["Destination"],
                                 Route=route(link), BoardedAt=at, Departure=dep, Due=due, ArrivedAt=None)
            if stage in {"Accepted", "Completed"}:
                ride = self.trip
                require(ride and key == ride["OperationKey"] and ride["ArrivedAt"] is None, where + " 调换行程或重复到站")
                if pulse and pulse["OperationKey"] == key:
                    require(pulse["Passive"] and pulse["Effective"] == at - ride["BoardedAt"] and
                            pulse["Expected"] == ride["Due"] - ride["BoardedAt"], where + " 被动行程计时不符")
                if stage == "Completed":
                    require(at == ride["Due"] and self.here == ride["Destination"], where + " 早到或到错目的地")
                    ride["ArrivedAt"] = at
        if self.trip and self.trip["ArrivedAt"] is None:
            require(self.here == "enroute" and now < self.trip["Due"], where + " 在途位置或期限错误")
        require(log == self.trip, where + " 最新行程与上车、到站事实不符")

    def attendance(self, part, origin, before, budget, new, wage, where):
        rows = part["Economy"].get("Roster")
        now = ticks(part["Run"]["Now"])
        require((rows is not None) == bool(self.rows) and
                [row["Job"] for row in rows or []] == list(self.rows), where + " 班表覆盖范围不符")
        unpaid, started = 0, set()
        for row in rows or []:
            name, entry = row["Job"], row["Last"]
            job, prior = self.shift_jobs[name], self.rows[name]
            old, shift = prior["Last"], job["Shift"]
            paying = wage is not None and wage["Job"] == name
            if old == entry and (not old or old["EndedAt"] is not None):
                require(not paying and row == prior, where + " 没有实际出勤的工资或名额变动")
                continue
            require(entry and entry["Site"] == shift["Site"] and entry["Job"] == name, where + " 缺少原工单或场地错误")
            key, start, end = entry["OperationKey"], entry["StartedAt"], entry["EndedAt"]
            open_at = start - (start - shift["Opens"] * MINUTE) % DAY
            close_at = open_at + (shift["Closes"] - shift["Opens"]) % 1440 * MINUTE
            level = before[job["Skill"]]
            duration = max(1, job["WorkMinutes"] - (level - job["Minimum"])) * MINUTE
            deadline = min(close_at, start + 4 * duration)
            units = prior["Units"] if prior["Window"] == open_at else 0
            require(origin == shift["Site"] and budget >= job["PayFen"] and level >= job["Minimum"] and
                    units < shift.get("Limit", 1) and self.started.get(key) == ("attend", start) and
                    open_at <= start <= deadline - duration and entry["OpensAt"] == open_at and
                    entry["ClosesAt"] == close_at and entry["FinishBy"] == deadline and entry["Required"] == duration,
                    where + " 不符合地点、资格、名额、有效工时或原班次")
            if "RequiredTool" in job:
                require(job["RequiredTool"] in self.ready_at_start[key] & self.tools, where + " 缺少工具")
            if key in new:
                require(key not in started and (not old or old["EndedAt"] is not None), where + " 重复开工")
                started.add(key)
                progress, at = 0, start
            else:
                require(old and old["EndedAt"] is None and old["OperationKey"] == key and old["StartedAt"] == start,
                        where + " 在办工单被替换")
                progress, at = old["Effective"], self.at
            # 两次观察之间可以暂停。有效工时不能回退，不能多于墙钟时间，且必须与在办快照一致。
            for event in part["Run"]["Events"]:
                watch = event.get("Watch")
                if not watch or watch["Pulse"]["OperationKey"] != key:
                    continue
                pulse, stamp = watch["Pulse"], ticks(event["At"])
                require(watch["At"] == stamp and not pulse["Passive"] and pulse["Expected"] == duration and
                        pulse["FinishBy"] == deadline and 0 <= pulse["Effective"] - progress <= stamp - at,
                        where + " 观察中的原键、截止或有效投入错误")
                progress, at = pulse["Effective"], stamp
            until = now if end is None else end
            effort, result = entry["Effective"], entry["Result"]
            require(0 <= effort - progress <= until - at and until <= now and effort <= duration and
                    (end is None) == (result == "OnDuty") and paying == (result == "Paid"), where + " 考勤进度或终态错误")
            expected = dict(prior, Last=entry)
            if paying:
                require(end <= deadline and effort == duration and self.here == shift["Site"] and
                        wage["At"] == end and wage["OperationKey"] == key, where + " 工资缺少完工凭据")
                expected.update(Units=units + 1, Total=prior["Total"] + 1, Window=open_at)
                if self.trip and self.trip["ArrivedAt"] is not None and self.trip["ArrivedAt"] <= start:
                    self.actions["after_ride"] += 1
            elif end is None:
                require(self.here == shift["Site"] and now < deadline and effort < duration, where + " 在办已超期或离场")
                unpaid += 1
            else:
                require(result in {"Left", "Interrupted", "MissingTool", "Expired"} and effort < duration and
                        (result != "Expired" or end == deadline) and
                        (result != "Left" or self.here != origin), where + " 未结清工单的原因错误")
            require(row == expected, where + " 名额或累计计数不符")
            self.rows[name] = row
        require(unpaid <= 1 and started == {k for k in new if self.started[k][0] == "attend"}, where + " 工单和活动不一一对应")

    def step(self, part, where):
        previous = set(self.started)
        origin, before, budget = self.here, self.skills, self.employer
        billed, earned = len(self.payments), len(self.wages)
        now = ticks(part["Run"]["Now"])
        last = self.at
        for event in part["Run"]["Events"]:
            stamp = ticks(event["At"])
            require(last <= stamp <= now, where + " 事件时间倒退或越界")
            last = stamp
            decision = event.get("Decision")
            if decision:
                require(clock(stamp) in decision["Experience"], where + " 观察时刻不属于本轮")
                meaning = (decision.get("Interpretation") or {}).get("Meaning")
                if meaning and meaning["Kind"] == "multiple" and meaning["Sequence"] is None:
                    status = event["Latest"]
                    require(status["Stage"] == "Compound" and not status["OperationKey"] and not status["Action"],
                            where + " 没有完整顺序的表态不得启动行动")
                    self.actions["unresolved"] += 1
        completed = super().step(part, where)
        new = self.started.keys() - previous
        self.travel(part, origin, new, None if billed == len(self.payments) else self.payments[-1], where)
        self.attendance(part, origin, before, budget, new,
                        None if earned == len(self.wages) else self.wages[-1], where)
        self.at = now
        return completed


# 下面只约束已归档的对照设计和证据覆盖。自由运行没有规定答案，也不要求下一次模型走相同的路。
def check_conditions(records, counts):
    def inputs(name):
        return deepcopy({k: v for k, v in records[name].items() if k not in {"Parts", "Role", "Meaning", "Rounds", "End"}})

    for a, b in (("district", "published"), ("wharf", "posted")):
        simpler = inputs(b)
        for l in simpler["Environment"]["Links"]:
            if "Service" in l:
                require(l["Service"].pop("PostArrival") is True, "未公布抵达时间")
        for job in simpler["Jobs"]:
            if "Shift" in job:
                require(job["Shift"].pop("PostLastStart") is True, "未公布开工时刻")
        require(inputs(a) == simpler, "两组公告对照存在其他输入差异")
    short = inputs("short")
    short["Environment"]["Economy"]["OpeningFen"] += 1
    require(inputs("wharf") == short, "初始资金差异应仅有一分")
    longer = inputs("day")
    limit = longer["Jobs"][0]["Shift"]
    require(limit["Closes"] == 520, "长班配置已变")
    limit["Closes"] = 463
    require(inputs("posted") == longer, "延长收班的输入还改动了其他条件")
    require(counts["day"]["after_ride"] and counts["day"]["attend"] == 3 and counts["day"]["scheduled"] and
            counts["wharf"]["scheduled"] and not counts["wharf"]["after_ride"] and
            counts["posted"]["attend"] == 2 and not counts["posted"]["ride"] and
            counts["short"]["paid_ride"] and not counts["short"]["after_ride"] and
            counts["district"]["unresolved"] and counts["published"]["paid_serve"], "缺少真实的分支证据")


def negative_cases(folder, day):
    bad = folder / "bad.json"

    def save(obj):
        bad.write_text(json.dumps(obj, ensure_ascii=False), encoding="utf-8")

    def reject(change, replay=False):
        forged = deepcopy(day)
        change(forged["Parts"])
        try:
            audit(forged, RosterLedger)
        except ValueError:
            pass
        else:
            raise ValueError(f"独立核对漏过了 {change}")
        if replay:
            save(forged)
            run("--replay", bad, error="与记录不同")

    def entry(parts, t):
        return parts[t - 1]["Economy"]["Roster"][0]["Last"]

    # 原始第 22 段完成乘船。24 段为在办工单，26 段结薪。每次只改一个事实。
    for field in ("OperationKey", "Departure", "Due", "ArrivedAt", "BoardedAt"):
        def alter_trip(parts):
            parts[21]["Transit"]["Latest"][field] += 1
        reject(alter_trip, field == "Due")
    for field in ("OperationKey", "OpensAt", "ClosesAt", "StartedAt", "FinishBy", "Required", "Effective", "EndedAt"):
        def alter_job(parts):
            entry(parts, 26)[field] -= 1
        reject(alter_job, field == "Effective")
    reject(lambda parts: entry(parts, 24).update(Site="dock"))
    reject(lambda parts: entry(parts, 24).update(Effective=0))
    reject(lambda parts: entry(parts, 26).update(Result="Expired"))
    reject(lambda parts: parts[25]["Economy"]["Roster"][0].update(Units=2))
    reject(lambda parts: parts[25]["Economy"]["Roster"][0].update(Window=0))
    reject(lambda parts: parts[25]["Economy"]["Roster"][0].update(Total=0))
    reject(lambda parts: parts[18]["Transit"].update(Latest=parts[21]["Transit"]["Latest"]))
    reject(lambda parts: parts[21]["Run"]["Events"][0]["Decision"].update(Experience="别的时间"))
    reject(lambda parts: parts[23]["Run"]["Events"][-1]["Watch"]["Pulse"].update(Effective=0))

    for field, value in (("Site", "unknown"), ("Opens", 1440), ("Closes", 422), ("Limit", 0)):
        jobs = deepcopy(day["Jobs"])
        jobs[0]["Shift"][field] = value
        save(jobs)
        run("--environment", ENVS / "wharf.json", "--jobs", bad, error="参数无效")
    for minutes in ([], [1, 1439], [0, 0], [1440]):
        env = deepcopy(day["Environment"])
        env["Links"][0]["Service"]["Minutes"] = minutes
        save(env)
        run("--environment", bad, error="参数无效")
    save([None])
    run("--market", "--jobs", bad, error="职位表参数无效")
    run("--market", "--jobs", ENVS / "district-jobs.json", error="不能装配到岗班次")
    run("--environment", ENVS / "district.json", "--market", error="不能与其他模式混用")


def check_resume(folder):
    first, resumed, bad = (folder / n for n in ("first.json", "resumed.json", "changed.json"))
    run("--minutes", 200, "--rounds", 3, "--record", first)
    original = load(first)
    audit(original, RosterLedger)
    altered = deepcopy(original)
    altered["Parts"][0]["Economy"]["Roster"][0]["Units"] = 1
    bad.write_text(json.dumps(altered, ensure_ascii=False), encoding="utf-8")
    run("--resume", bad, "--rounds", 2, "--record", resumed, error="与记录不同")
    require(not resumed.exists(), "伪造的班额获准续跑")
    run("--resume", first, "--rounds", 3, "--record", resumed)
    data = load(resumed)
    require(data["Parts"][:3] == original["Parts"] and len(data["Parts"]) == 6, "前缀被改写或本次没有续跑")
    audit(data, RosterLedger)
    run("--replay", resumed)
    explicit = folder / "explicit.json"
    run("--environment", ENVS / "district.json", "--jobs", ENVS / "district-jobs.json",
        "--minutes", 200, "--rounds", 6, "--record", explicit)
    require(data == load(explicit), "内外两份环境或连续执行不一致")
    # 只配置班车时没有考勤账；只配置现场岗位时仍追踪无班次交通。
    for name, env, jobs in (("ferry", "wharf", None), ("shift", "wharf", "wharf-day-jobs")):
        spec = load(ENVS / (env + ".json"))
        if jobs:
            spec["Links"][0].pop("Service")
        standalone = folder / (name + ".json")
        bad.write_text(json.dumps(spec, ensure_ascii=False), encoding="utf-8")
        run("--environment", bad, *(("--jobs", ENVS / (jobs + ".json")) if jobs else ()),
            "--minutes", 200, "--rounds", 4, "--record", standalone)
        audit(load(standalone), RosterLedger)
        run("--replay", standalone)


def check_overnight(folder):
    # 同一已结薪前缀跨过午夜。第一次醒来仍在原班，第二次跨过了下一次开班。
    env = load(ENVS / "wharf.json")
    env.update(StartHour=23, DeliverySeconds=10800)
    job = load(ENVS / "wharf-jobs.json")[1]
    job.update(StudyMinutes=1, WorkMinutes=4)
    job["Shift"].update(Opens=20, Closes=15, Limit=1)
    layout, jobs, saved = (folder / f"late-{k}.json" for k in ("map", "jobs", "start"))
    layout.write_text(json.dumps(env, ensure_ascii=False), encoding="utf-8")
    jobs.write_text(json.dumps([job], ensure_ascii=False), encoding="utf-8")
    run("--environment", layout, "--jobs", jobs, "--minutes", 120, "--rounds", 3, "--record", saved)
    first = load(saved)
    audit(first, RosterLedger)
    paid = first["Parts"][-1]["Economy"]
    require(paid["Roster"][0]["Units"] == 1 and paid["Roster"][0]["Window"] == 20 * MINUTE,
            "离开前未取得原班工资")
    for hours in (1, 2):
        path = folder / f"late-{hours}.json"
        run("--resume", saved, "--away", 3, hours, "--rounds", 4, "--record", path)
        data = load(path)
        audit(data, RosterLedger)
        require(data["Parts"][:3] == first["Parts"], "跨日续跑改写已支付前缀")
        # 只取当下真正看见的公告。记忆里可能同时有上一班余量，不能据此认定当前有名额。
        current = [(ticks(event["At"]), line) for part in data["Parts"][3:] for event in part["Run"]["Events"]
                   if event.get("Decision") for line in event["Decision"]["Experience"].splitlines()
                   if line.startswith("我现在注意到：累计工资")]
        if hours == 1:
            require(any(t < DAY + 15 * MINUTE and "本班已满" in line for t, line in current) and
                    any(DAY + 15 * MINUTE <= t < DAY + 20 * MINUTE and "未开班" in line for t, line in current),
                    "跨午夜提前恢复名额或错过收班")
        else:
            require(any(t >= DAY + 20 * MINUTE and "在场余1单" in line for t, line in current),
                    "新班未恢复名额")
        require(data["Parts"][-1]["Economy"] == paid, "只因时间流逝就改变实际收入或已付班次")


def main():
    records, counts, totals = {}, {}, Counter()
    for name in ("district", "published", "wharf", "posted", "short", "day"):
        path = BASE / (name + ".json")
        record = records[name] = load(path)
        require(record["Source"] == "DeepSeek" and len(record["Parts"]) == record["Rounds"], "缺少完整自由运行")
        counts[name] = audit(record, RosterLedger)
        run("--replay", path)
        for side in ("Role", "Meaning"):
            totals.update(record[side])
        print(name, record["Rounds"], "turns", dict(counts[name]))
    check_conditions(records, counts)
    with TemporaryDirectory() as tmp:
        check_resume(Path(tmp))
        check_overnight(Path(tmp))
        negative_cases(Path(tmp), records["day"])
    print("Verified full tapes only", dict(totals))
    print("Shift, timetable, independent accounts, replay, continuation and rejection checks passed offline.")


if __name__ == "__main__":
    main()
