"""离线验收 CLI、可重演母本、分叉、双人交互以及本地回放的数据边界。"""
import argparse
import json
from pathlib import Path
import re
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / "samples/Avls.Daybook/bin/Release/net9.0/Avls.Daybook.dll"
BASE = ROOT / "docs/evidence/daybook/deepseek.json"


def run(*args, expected=0, text=""):
    result = subprocess.run(["dotnet", str(APP), *map(str, args)], cwd=ROOT, input=text,
                            encoding="utf-8", capture_output=True, timeout=120)
    if result.returncode != expected:
        raise RuntimeError(f"{args} returned {result.returncode}: {result.stderr}")
    return result.stdout


def read_page(file):
    page = file.read_text(encoding="utf-8")
    block = re.search(r'<script type="application/json" id="data">(.*?)</script>', page, re.S)
    if not block or "<" in block[1]:
        raise ValueError("回放中的人物资料没有安全编码")
    data = json.loads(block[1])
    for n, entry in enumerate(data["events"], 1):
        if entry["id"] != n or any(not 0 < p < n for p in entry["parents"]):
            raise ValueError(f"证据链不连续，事件 {n}")
    for frame in data["frames"]:
        decision = data["events"][frame["entryId"] - 1]
        if decision["kind"] != "decision" or decision["source"] != "life":
            raise ValueError("决定没有指向开始记录")
        for memory in frame["recall"]:
            local = [] if memory["kind"] == "Background" else memory["sources"] or [memory["id"]]
            actual = [data["events"][n - 1] for n in memory["origins"]]
            if [e["memoryId"] for e in actual] != local or any(
                    e["actor"] != decision["actor"] or e["id"] >= decision["id"] or
                    e["kind"] != ("belief" if memory["kind"] == "Belief" else "perceived") for e in actual):
                raise ValueError("回忆来源跨人、跨类型或引入了未来事件")
        if frame["prompt"]:
            options = json.loads(frame["prompt"])["行动清单"]
            if not 1 <= frame["choice"] <= len(options):
                raise ValueError("选择超出本轮行动清单")
    return data


def verify(tmp, out):
    # 以下序号只核对版本库里的特定实验，不能成为生产规则或新模型采样的断言。
    page = tmp / "run.html"
    save = tmp / "save.json"
    run("--load", BASE, "--save", save, "--html", page, "--summary")
    original = read_page(page)
    v1, upgraded = [json.loads(path.read_text(encoding="utf-8")) for path in (BASE, save)]
    if v1["version"] != 1 or upgraded["version"] != 2 or upgraded["inputs"] != v1["inputs"]:
        raise ValueError("旧版迁移改变了已采用的模型选择")
    if upgraded["digest"] != original["digest"] or upgraded["digest"] == v1["digest"]:
        raise ValueError("图册和记忆出处没有纳入新版重放摘要")
    run("--load", save, "--summary")
    save.write_text(json.dumps({**upgraded, "version": 1}), encoding="utf-8")
    run("--load", save, "--summary", expected=2)
    if len(original["frames"]) != 7 or original["frames"][1]["entryId"] != 49:
        raise ValueError("真实模型的记录与文档不符")
    if not any(m["origins"] == [38, 45] for m in original["frames"][1]["recall"]):
        raise ValueError("第二次决定无法回溯连错的两次亲历")

    run("--load", BASE, "--before", 6, "--minutes", 90, "--save", save, "--html", page, "--summary")
    fork = read_page(page)
    if original["frames"][:5] != fork["frames"][:5] or fork["frames"][5]["by"] != "planner":
        raise ValueError("分叉前缀或接管来源错误")
    if fork["events"][106]["kind"] != "reading" or fork["ledger"]["count"] != 1:
        raise ValueError("分叉的购买和测量证据与文档不符")
    run("--load", save, "--why", 107)
    run("--load", save, "--before", 2, "--save", save, expected=2)

    # 人工的普通文本只能作为信念。中途退出保留已经接纳的工作，不能把输入嵌进页面脚本。
    belief = "</script><p>only a belief</p>"
    run("--manual", "--save", save, "--html", page, "--summary", expected=130, text=f"1 {belief}\nq\n")
    if read_page(page)["frames"][0]["belief"] != belief:
        raise ValueError("人工输入未能无损往返")
    run("--load", save, "--minutes", 5, "--save", save, "--summary")
    run("--load", save, "--summary")

    run("--case", "pair", "--minutes", 1440, "--save", save, "--summary")
    run("--load", save, "--html", out / "pair.html", "--summary")
    result = read_page(out / "pair.html")
    if not {"loan", "returned", "page", "card"} <= {e["kind"] for e in result["events"]}:
        raise ValueError("双人样例缺少借还或创作交互")


def ancestors(events, root):
    seen, pending = set(), [root]
    while pending:
        number = pending.pop()
        if number not in seen:
            seen.add(number)
            pending.extend(events[number - 1]["parents"])
    return seen - {root}


def experiments(tmp, out):
    # 复核手册所选样本。编号和数字只用于检测实验记录是否随代码改动而过时。
    week = out / "week.html"
    summary = run("--case", "pair", "--seed", 9, "--minutes", 10080, "--html", week, "--summary")
    data = read_page(week)
    events = data["events"]
    if (len(events), len(data["frames"]), data["ledger"]["count"]) != (4790, 447, 30):
        raise ValueError("一周的记录总数与报告不符")
    prior = ancestors(events, 4292)
    if len(prior) != 1624 or not {3971, 3975} <= prior:
        raise ValueError("归还记录缺少购买或借出凭据")
    for n, kind in [(3971, "purchase"), (3975, "loan"), (4292, "returned")]:
        if events[n - 1]["kind"] != kind or "stock-book-1" not in events[n - 1]["detail"]:
            raise ValueError("交接的书不是同一实例")
    for n in (3951, 3955):
        actor = events[n - 1]["actor"]
        for kind in ("show", "card", "sketch", "page", "watch"):
            entry = events[n - 1]
            if entry["kind"] != kind or entry["actor"] != actor:
                raise ValueError("图卡缺少作者亲自观察和创作的依据")
            n = entry["parents"][-1]
    if any(e["source"] == "work" and e["at"] // 864_000_000_000 in (5, 6) for e in events):
        raise ValueError("周末不应产生工作记录")

    counts = run("--seed", 0, "--compare", 128)
    if "142/1152" not in counts or "37/1152" not in counts:
        raise ValueError("固定工作量对照与报告不符")
    archive = tmp / "month.json"
    month = run("--case", "pair", "--seed", 9, "--minutes", 43200, "--save", archive, "--summary")
    digest = json.loads(archive.read_text(encoding="utf-8"))["digest"]
    if month != run("--load", archive, "--summary") or digest not in BASE.with_name("README.md").read_text(encoding="utf-8"):
        raise ValueError("独立重演失败或三十天摘要与报告不符")
    (out / "experiments.txt").write_text("\n".join([summary, counts, month, digest]), encoding="utf-8")
    print("Daybook week, paired controls and month matched the experiment report.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", nargs="?", type=Path, default=ROOT / "TestResults/DaybookCli")
    parser.add_argument("--extended", action="store_true", help="另验收一周交互、128 对独立试验和三十天重演")
    args = parser.parse_args()
    destination = args.output.resolve()
    destination.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=destination) as folder:
        verify(Path(folder), destination)
        if args.extended:
            experiments(Path(folder), destination)
    print("Daybook offline CLI and replay checks passed.")
