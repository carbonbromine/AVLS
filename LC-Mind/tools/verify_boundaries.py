"""按 Release 求值结果检查 Mind 的依赖、编译输入、项目覆盖和警告策略。"""
import argparse
import json
import re
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CORE = "Avls.Life.Mind"
BRIDGE = CORE + ".Framework"
SDK = "Avls.Framework"
GEN = SDK + ".Generators"
ACTIVITY = "Avls.Life.Activity"
TEST = CORE + ".Tests"
DTO = CORE + ".Sdk"
LEDGER = CORE + ".Proposals"
PSYCHE, MOTIVE = "Avls.Life.Psyche", "Avls.Life.Motivation"
DEPS = {CORE: [], DTO: [], LEDGER: [CORE, DTO], BRIDGE: [CORE, DTO, LEDGER, SDK, GEN],
        PSYCHE: [DTO, SDK, GEN], MOTIVE: [DTO, SDK, GEN],
        "Integration": [BRIDGE, SDK, GEN, ACTIVITY, PSYCHE, MOTIVE],
        "Simulation": [CORE], TEST: ["Simulation", "Integration"]}
TEST_PACKAGES = {"xunit": "2.9.2", "xunit.runner.visualstudio": "2.8.2",
                 "coverlet.collector": "6.0.2", "Microsoft.NET.Test.Sdk": "17.12.0"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def dotnet(*args):
    return subprocess.check_output(["dotnet", *args], cwd=ROOT).decode("utf-8-sig")


def verify(avls, output):
    sources = [ROOT / name for name in ("src", "tests", "tools", "samples")]
    projects = [file for folder in sources for file in folder.rglob("*.csproj")
                if not {"obj", "bin"}.intersection(file.relative_to(ROOT).parts)]
    local = {p.stem: p.resolve() for p in projects}
    require(len(projects) == len(local) and local.keys() == DEPS.keys(), f"项目集合发生变化 {projects}")
    upstream = {name: (avls / name / (name + ".csproj")).resolve() for name in [SDK, GEN, ACTIVITY]}
    targets = {**upstream, **local}
    listing = dotnet("sln", "LC-Mind.slnx", "list").replace("\\", "/").splitlines()
    compiled, results = set(), []
    for name, path in sorted(local.items()):
        require(path.relative_to(ROOT).as_posix() in listing, f"未加入解决方案 {name}")
        raw = dotnet("msbuild", str(path), "-nologo", "-p:Configuration=Release", f"-p:AvlsSource={avls}",
                     "-getItem:Compile,ProjectReference,PackageReference,Reference",
                     "-getProperty:TargetFramework,Nullable,TreatWarningsAsErrors,GenerateDocumentationFile,LangVersion,NoWarn")
        info = json.loads(raw)
        props = info["Properties"]
        for key, expected in {"TargetFramework": "net9.0", "Nullable": "enable", "GenerateDocumentationFile": "true",
                              "TreatWarningsAsErrors": "true", "LangVersion": "latest"}.items():
            require(props[key] == expected, f"{name} {key}={props[key]}")
        # SDK 自带的 NoWarn 默认项不能用来代替源码中禁用 1591 的检查。
        require("1591" not in props["NoWarn"], f"{name} 屏蔽 XML 警告")
        items = info["Items"]
        refs = items["ProjectReference"]
        require(sorted(Path(ref["FullPath"]).resolve() for ref in refs) == sorted(targets[x] for x in DEPS[name]),
                f"{name} 引用了未审查的项目")
        for ref in refs:
            if Path(ref["FullPath"]).stem == GEN:
                require(ref.get("OutputItemType") == "Analyzer" and ref.get("ReferenceOutputAssembly") == "false",
                        f"{name} 生成器只能作为分析器")
            else:
                require(ref.get("ReferenceOutputAssembly", "true") == "true", f"{name} 缺少运行引用")
        packages = {p["Identity"]: p["Version"] for p in items["PackageReference"]}
        require(packages == (TEST_PACKAGES if name == TEST else {}), f"{name} 包依赖异常 {packages}")
        require(not items["Reference"], f"{name} 引用额外程序集")
        code = {Path(item["FullPath"]).resolve() for item in items["Compile"]}
        require(code, f"{name} 没有编译输入")
        for source in code:
            shared = name in ("Integration", "Simulation") and source == ROOT / "tests/DayFixture.cs"
            require(source.is_file() and (shared or source.is_relative_to(path.parent)), f"跨目录编译 {source}")
            if name in (CORE, BRIDGE, DTO, LEDGER, PSYCHE, MOTIVE):
                body = re.sub(r"//[^\n]*|/\*.*?\*/", "", source.read_text(encoding="utf-8-sig"), flags=re.S)
                require(not re.search(r"\bAvls\s*\.\s*(?:Kernel|Hosting|Life\s*\.\s*Activity)\b", body),
                        f"{source} 直接使用了内核、宿主或行为实现")
                if name in (CORE, DTO, LEDGER):
                    require(not re.search(r"\bAvls\s*\.\s*Framework\b", body), f"{source} 计算层依赖框架")
        compiled.update(code)
        results.append(dict(project=name, sources=len(code), dependencies=DEPS[name], packages=packages,
                            documentation=props["GenerateDocumentationFile"], warningsAsErrors=props["TreatWarningsAsErrors"]))
        print(f"{name}  sources={len(code)}  refs={DEPS[name]}  packages={len(packages)}")
    actual = {file.resolve() for folder in sources for file in folder.rglob("*.cs")
              if not {"obj", "bin"}.intersection(file.relative_to(ROOT).parts)}
    require(actual == compiled, f"编译集合差异 {actual ^ compiled}")
    for file in (ROOT / "Directory.Build.props", ROOT / "tests/Directory.Build.targets", *projects):
        require(not re.search(r"<(?:NoWarn|WarningsNotAsErrors|WarningsAsMessages)\b", file.read_text(encoding="utf-8-sig")),
                f"{file} 不能设置告警豁免")
    if output:
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_text(json.dumps({"uniqueSources": len(compiled), "projects": results}, indent=2) + "\n", encoding="utf-8")
    print(f"Release dependency checks passed. {len(compiled)} unique source files.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--avls-source", type=Path, default=ROOT.parent / "src")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    verify(args.avls_source.resolve(), args.output)
