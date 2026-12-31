"""运行 Mind 验收，可同时按固定的 src 源码基线执行完整 AVLS 验收。"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
from tempfile import mkdtemp
import xml.etree.ElementTree as ET

from verify_boundaries import ROOT, require

BASE = json.loads((ROOT / "tests/behavior-baseline.json").read_text(encoding="utf-8"))
ART = ROOT / ".artifacts"
PACKAGES = ["coverlet.collector/6.0.2", "microsoft.net.test.sdk/17.12.0", "xunit/2.9.2", "xunit.runner.visualstudio/2.8.2"]
BASE_TESTS = {"avls.kernel.tests": 208, "avls.framework.tests": 96, "avls.framework.generators.tests": 26,
              "avls.life.activity.tests": 122}


class Gate:
    """运行一个子进程只对应一份日志。失败立即停止，避免沿用旧产物申报成功。"""

    def __init__(self, output, source, full, flow_only=False):
        self.output = output
        self.source = source
        # 日常双击只更新 Mind 结果，保留最近一次完整验收的独立日志与统计。
        self.evidence = output / ("flow-checks" if flow_only else "acceptance" if full else "mind-checks")
        self.evidence.mkdir(parents=True, exist_ok=True)
        self.logs = []
        self.env = dict(os.environ, DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                        DOTNET_CLI_UI_LANGUAGE="en", VSLANG="1033", PYTHONUTF8="1",
                        BuildInParallel="false", RestoreBuildInParallel="false", UseSharedCompilation="false")

    def run(self, name, *args, cwd=ROOT):
        log = self.evidence / (name + ".log")
        print(f"[{name}] {' '.join(map(str, args))}", flush=True)
        with log.open("wb") as stream:
            proc = subprocess.run(list(map(str, args)), cwd=cwd, env=self.env, stdout=stream, stderr=subprocess.STDOUT)
        if proc.returncode != 0:
            print(log.read_text(encoding="utf-8-sig", errors="replace")[-5000:], file=sys.stderr)
            raise RuntimeError(f"{name} 失败，退出码 {proc.returncode}，见 {log}")
        self.logs.append(log.name)
        return log

    def tests(self, name, solution, cwd, *options):
        results = self.evidence / name
        results.mkdir(exist_ok=True)
        # 用独立子目录隔离历史 TRX，同一次完整验收中严禁把旧结果计入本次。
        folder = Path(mkdtemp(dir=results, prefix="run-"))
        self.run(name, "dotnet", "test", solution, "-c", "Release", "--no-build", "--no-restore",
                 "-m:1", "--logger", "console;verbosity=normal", "--logger", "trx",
                 "--results-directory", folder, *options, cwd=cwd)
        counts = {}
        for trx in sorted(folder.glob("*.trx")):
            doc = ET.parse(trx)
            counters = doc.find(".//{*}Counters").attrib
            definitions = doc.findall(".//{*}UnitTest")
            assembly = Path(definitions[0].attrib["storage"]).stem.lower()
            total = int(counters["total"])
            require(total > 0 and int(counters["passed"]) == total and int(counters["executed"]) == total,
                    f"测试中有未执行或未通过的项目 {trx}")
            require(assembly not in counts, f"测试程序集重复 {assembly}")
            counts[assembly] = total
        require(counts, "没有收到 TRX")
        print(name, counts, flush=True)
        return {"counts": counts, "trx": folder.relative_to(self.evidence).as_posix()}

    def flow(self, build=False):
        """复用真实集成宿主。只有这次进程的九个检查点都通过，才发布可播放的记录。"""
        if build:
            self.run("flow-build", "dotnet", "build", "tests/Integration/Integration.csproj",
                     "-c", "Release", "-warnaserror", "-m:1", "--disable-build-servers",
                     f"-p:ArtifactsPath={ART}", f"-p:AvlsSource={self.source}",
                     "-p:ShouldUnsetParentConfigurationAndPlatform=false")
        source = self.evidence / "flow.json"
        log = self.run("work-injury", "dotnet", ART / "bin/Integration/release/Integration.dll",
                       "--flow", source)
        if build:
            print(log.read_text(encoding="utf-8-sig"), flush=True)
        raw = source.read_text(encoding="utf-8-sig")
        # 数值超出浏览器安全整数范围时按十进制字符串展示，避免最大逻辑刻度被取整。
        data = json.loads(raw, parse_int=lambda n: int(n) if abs(int(n)) < 2**53 else n)
        rows = data["Steps"]
        require([step["Id"] for step in rows] == ["initial", "sense", "think", "denied", "approved",
                "working", "replay", "injury", "verify"], "回放顺序不完整")
        require(data["Passed"] and all(step["Passed"] for step in rows), "重伤场景断言失败")
        require([p["Id"] for p in data["Packages"]] == ["read-cue", "judge-work"], "实际选包顺序不符")
        template = (ROOT / "tools/work-injury.template.html").read_text(encoding="utf-8")
        require(template.count("__FLOW_DATA__") == 1, "缺少唯一的回放数据入口")
        payload = json.dumps(data, ensure_ascii=False, separators=(",", ":")).replace("<", "\\u003c")
        page = self.output / "work-injury.html"
        (self.output / "work-injury.json").write_bytes(source.read_bytes())
        page.write_text(template.replace("__FLOW_DATA__", payload), encoding="utf-8")
        print(f"流程回放 {page}", flush=True)
        return {"steps": len(rows), "passed": True, "file": page.name,
                "sha256": hashlib.sha256(source.read_bytes()).hexdigest()}

    def motivation(self):
        """只用本轮真实 Framework 事件生成离线报告，重复执行检测时序漂移。"""
        source = self.evidence / "motivation.json"
        replay = self.evidence / "motivation-repeat.json"
        binary = ART / "bin/Integration/release/Integration.dll"
        self.run("motivation", "dotnet", binary, "--motivation", source)
        self.run("motivation-repeat", "dotnet", binary, "--motivation", replay)
        require(source.read_bytes() == replay.read_bytes(), "重放输出不一致")
        data = json.loads(source.read_text(encoding="utf-8-sig"))
        scenarios = data["Scenarios"]
        require(data["Passed"] and len(scenarios) >= 12, "心理虚拟场景不完整")
        require(all(s["Steps"] and s["Checks"] and all(c["Passed"] for c in s["Checks"])
                    for s in scenarios), "心理交互断言失败")
        template = (ROOT / "tools/motivation.template.html").read_text(encoding="utf-8")
        require(template.count("__TRACE_JSON__") == 1, "回放模板缺少唯一数据入口")
        raw = json.dumps(data, ensure_ascii=False, separators=(",", ":")).replace("<", "\\u003c")
        (self.output / "motivation.json").write_bytes(source.read_bytes())
        (self.output / "motivation.html").write_text(template.replace("__TRACE_JSON__", raw), encoding="utf-8")
        return dict(scenarios=len(scenarios), checks=sum(len(s["Checks"]) for s in scenarios),
                    steps=sum(len(s["Steps"]) for s in scenarios), identicalReplay=True,
                    sha256=hashlib.sha256(source.read_bytes()).hexdigest(), passed=True)

    def mind(self):
        options = [f"-p:ArtifactsPath={ART}", f"-p:AvlsSource={self.source}",
                   "-p:ShouldUnsetParentConfigurationAndPlatform=false"]
        self.run("mind-restore", "dotnet", "restore", "LC-Mind.slnx", "--disable-parallel", "-m:1", *options)
        self.run("mind-build", "dotnet", "build", "LC-Mind.slnx", "-c", "Release", "--no-restore",
                 "-warnaserror", "--disable-build-servers", "-m:1", *options)
        result = self.tests("mind-tests", "LC-Mind.slnx", ROOT, *options)
        require(result["counts"].get("avls.life.mind.tests", 0) >= 152, "缺少 Mind、提案、分权或心理动机插件测试")
        result["motivation"] = self.motivation()
        load_file = self.output / "motivation-load.json"
        self.run("motivation-load", "dotnet", ART / "bin/Integration/release/Integration.dll",
                 "--motivation-load", load_file)
        load = json.loads(load_file.read_text(encoding="utf-8-sig"))
        require(load["Passed"] and load["Actors"] == 48 and load["Turns"] == 68 and
                load["Calls"] == 100 and load["Missed"] == load["Extra"] == load["DifferentActors"] == 0,
                "并发角色的轨迹与串行回放存在差异")
        result["motivationLoad"] = load
        self.run("mind-dependencies", sys.executable, "tools/verify_boundaries.py",
                 "--avls-source", self.source, "--output", self.evidence / "boundaries.json")
        self.run("mind-examples", sys.executable, "tools/verify_examples.py", "--avls-source", self.source)
        self.env["DOTNET_TieredCompilation"] = "0"
        self.run("mind-integration", "dotnet", ART / "bin/Integration/release/Integration.dll", self.output / "integration.json")
        self.run("mind-simulation", "dotnet", ART / "bin/Simulation/release/Simulation.dll", self.output, ROOT / "tools/report.template.html")
        self.env.pop("DOTNET_TieredCompilation")
        result["xml"] = {}
        for project in ("Avls.Life.Mind", "Avls.Life.Mind.Framework", "Avls.Life.Mind.Sdk", "Avls.Life.Mind.Proposals",
                        "Avls.Life.Psyche", "Avls.Life.Motivation", "Integration", "Simulation", "Avls.Life.Mind.Tests"):
            doc = ET.parse(ART / f"bin/{project}/release/{project}.xml")
            result["xml"][project] = len(doc.findall(".//member"))
        result["hashes"] = compare_outputs(self.output)
        return result

    def upstream(self):
        home = self.source.parent
        def git(*args):
            return subprocess.check_output(["git", *args], cwd=home).decode("utf-8").strip()

        # 同仓提交会改变 HEAD。直接核验整个 src 的 Git 树，浅克隆也能检查源码基线。
        commit = git("rev-parse", "HEAD")
        def verify_checkout():
            require(git("rev-parse", "HEAD") == commit, "验收过程中发生了提交切换")
            require(git("rev-parse", "HEAD:src") == BASE["upstreamSourceTree"],
                    f"src 与固定的 Activity 基线 {BASE['upstream']} 不同")
            require(not git("status", "--porcelain"), "上游有未提交变动，不能声称固定版本通过")

        verify_checkout()
        def run(name, *cmd):
            return self.run("avls-" + name, *cmd, cwd=home)

        run("restore", "dotnet", "restore", "Avls.sln", "-m:1", "--disable-parallel")
        run("build", "dotnet", "build", "Avls.sln", "-c", "Release", "--no-restore", "-warnaserror", "-m:1", "--disable-build-servers")
        result = self.tests("avls-tests", "Avls.sln", home)
        require(result["counts"] == BASE_TESTS, "固定基线的四组共 452 项检查未完整执行")
        for name, project in (("device", "samples/Avls.DeviceSimulation"), ("life", "samples/Avls.LifeCorePrototype")):
            run(name, "dotnet", "run", "--project", project, "-c", "Release", "--no-build", "--no-restore")
        run("dependencies", sys.executable, "tools/verify_boundaries.py", self.evidence / "avls-msbuild")
        run("examples", sys.executable, "tools/verify_examples.py")
        result["repeat"] = self.tests("avls-generator-repeat", "tests/Avls.Framework.Generators.Tests", home)
        require(result["repeat"]["counts"] == {"avls.framework.generators.tests": 26}, "生成器复测未完整执行")
        run("benchmarks", "dotnet", "run", "--project", "tools/Avls.Benchmarks", "-c", "Release", "--no-build", "--no-restore")
        run("diff", "git", "diff", "--check")
        verify_checkout()
        result["commit"] = commit
        result["sourceBaseline"] = BASE["upstream"]
        result["sourceTree"] = BASE["upstreamSourceTree"]
        result["trackedChanges"] = 0
        return result


def compare_outputs(output):
    values = {}
    for name, expected in BASE["files"].items():
        data = (output / name).read_bytes()
        value = json.loads(data)
        digest = hashlib.sha256(data).hexdigest()
        normalized = hashlib.sha256(data.replace(b"\r\n", b"\n")).hexdigest()
        require(len(value) == expected["items"] and normalized == expected["normalized"],
                f"{name} 与改造前的行为基线不同，需审查差异")
        if name == "days.json":
            require(sum(len(s["Trace"]) for s in value) == BASE["trace_rows"], "轨迹条数不同")
        else:
            require(all(item["Passed"] for item in value), f"{name} 含未通过项目")
        values[name] = dict(items=len(value), sha256=digest, byteIdentical=digest == expected["sha256"],
                            normalizedIdentical=True)
        print(name, digest, flush=True)
    return values


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--avls-source", type=Path, default=ROOT.parent / "src")
    parser.add_argument("--output", type=Path, default=ROOT / "reports")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--full", action="store_true", help="核验 src 基线并运行原项目验收")
    mode.add_argument("--flow-only", action="store_true", help="只运行写作、审批与重伤场景并生成交互回放")
    parser.add_argument("--offline", action="store_true", help="只从本机 NuGet 包缓存还原")
    parser.add_argument("--prefer-cache", action="store_true", help="本地已有测试依赖时使用包缓存，否则正常还原")
    settings = parser.parse_args()
    cached = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages"))
    available = all((cached / p).is_dir() for p in PACKAGES)
    offline = settings.offline or (settings.prefer_cache and available)
    gate = Gate(settings.output.resolve(), settings.avls_source.resolve(), settings.full, settings.flow_only)
    status = gate.evidence / "result.json"
    result = {"status": "RUNNING", "sdk": subprocess.check_output(["dotnet", "--version"], cwd=ROOT).decode().strip(),
              "upstream": "NOT RUN", "logs": gate.logs, "offline": offline}

    def save():
        status.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    save()
    try:
        gate.run("environment", "dotnet", "--info")
        if offline:
            require(available or settings.flow_only, "本地包缓存不全，无法离线还原")
            gate.env["RestoreSources"] = str(cached.resolve())
        if settings.full:
            result["upstream"] = gate.upstream()
        if not settings.flow_only:
            result["mind"] = gate.mind()
        result["flow"] = gate.flow(build=settings.flow_only)
        if settings.full:
            gate.run("avls-final-status", "git", "status", "--porcelain", cwd=gate.source.parent)
            require(not (gate.evidence / "avls-final-status.log").read_bytes(), "验收结束时上游工作区必须保持干净")
        result["status"] = "PASS"
    except Exception as error:
        result.update(status="FAIL", error=str(error))
        raise
    finally:
        save()
    print(f"验收通过。证据文件 {status}", flush=True)


if __name__ == "__main__":
    main()
