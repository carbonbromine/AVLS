"""可选长时验收。在隔离输出目录编译探针，按全部原始经历独立重算 720 次取舍。"""
from collections import Counter
import json
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
from xml.etree import ElementTree

from verify_mind import ROOT, require
from verify_values import DAY, project


def build(folder, env):
    # 重用正式的测试装配和生成器，目录在 TestResults 下，项目和产物都不改动解决方案。
    tests = ElementTree.parse(ROOT / "tests/Avls.Life.Mind.Tests/Avls.Life.Mind.Tests.csproj")
    version = tests.find(".//PackageReference[@Include='xunit']").get("Version")
    probe = folder / "LongRun.csproj"
    probe.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup>
    <Using Include="Xunit" />
    <PackageReference Include="xunit" Version="{version}" />
    <ProjectReference Include="../../samples/Avls.MindLab/Avls.MindLab.csproj" />
    <ProjectReference Include="../../src/Avls.Framework.Generators/Avls.Framework.Generators.csproj"
                      OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
    <Compile Include="../../tests/Avls.Life.Mind.Tests/Rig.cs" Link="Rig.cs" />
    <Compile Include="../../tests/Avls.Life.Mind.Tests/IdentityRig.cs" Link="IdentityRig.cs" />
    <Compile Include="../../tests/Avls.Life.Mind.Tests/ValueFormationRig.cs" Link="ValueFormationRig.cs" />
    <Compile Include="../../tools/probes/ValueHistory.cs" Link="Program.cs" />
  </ItemGroup>
</Project>
""", encoding="utf-8")
    artifacts = folder / "output"
    subprocess.run(["dotnet", "build", probe, "-c", "Release", "--artifacts-path", artifacts, "-warnaserror"],
                   cwd=ROOT, check=True, env=env)
    return artifacts / "bin/LongRun/release/LongRun.dll"


def compare(path, life):
    profile, *frames, end = map(json.loads, path.read_text(encoding="utf-8-sig").splitlines())
    require(profile["Identity"]["MemoryDays"] == life and len(frames) == 360, "wrong observation budget")
    history, names, changes = [], [], []
    counts = Counter()
    origins = set()
    previous = 0
    for turn, snapshot in enumerate(frames, 1):
        frame = snapshot["Last"]
        now = frame["At"]
        before = project(profile, history, names, now)
        require(before == frame["Principles"], (turn, "changed before outcome"))
        if frame["Naming"] is not None:
            names.append((frame["Naming"], now, None))
        prior = before[0]["Pending"] if before else None
        # 探针固定每次只展示两种做法，各自成功后缓解一点。归还只能使用原先存在的牵挂。
        selected = snapshot["Recent"][-1]["Trade"]
        key = selected["OperationKey"]
        require(key > previous, "attempt repeated")
        previous = key
        need = "beta" if selected["Chosen"]["Phrase"].startswith("try") else "alpha"
        first, = [o for o in frame["Options"] if o["Need"] == need]
        other, = [o for o in frame["Options"] if o["Need"] != need]
        claim = prior["OperationKey"] if prior and prior["Need"] == need else None
        trade = dict(Turn=turn, At=now, FromTurn=turn, OperationKey=key, Chosen=first, Foregone=other, Claim=claim)
        history.append(dict(Trade=trade, At=now, Basis="Relieved", Change=1, ReturnedFor=claim))
        recent = [e for e in history if snapshot["At"] - e["At"] < life * DAY][-8:]
        require(snapshot["Recent"] == recent, (turn, "wrong trade or age"))
        rules = project(profile, history, names, snapshot["At"])
        require(snapshot["Principles"] == rules, (turn, "changed after outcome"))
        rule, = rules
        counts[rule["Pattern"]] += 1
        counts["doubt"] += int(rule["Reconsidering"])
        counts["most"] = max(counts["most"], rule["Periods"])
        if rule["Origin"]:
            origins.add(rule["Origin"]["Last"])
        if rule["Revision"] and (not changes or changes[-1] != rule["Revision"]):
            changes.append(rule["Revision"])
        require(all(abs(x["Points"]) <= 12 for x in frame["Adjustments"]), "unbounded effect")
    require(end["Principles"] == project(profile, history, names, end["At"]) and not end["Recent"] and
            end["Principles"][0]["Periods"] == 0 and end["At"] // DAY == 643, "wrong effect of absence")
    require(len(origins) == 1 and len(changes) == 76 and counts["most"] == min(8, life), "continuity or capacity")
    require({r["Priority"] for r in changes} == set(range(-4, 5)) and
            {r["Care"] for r in changes} == set(range(5)), "missing reversal or integration")
    print("memory", life, "days, decisions", len(frames), "changes", len(changes), "observations", dict(counts))


def main():
    env = os.environ.copy()
    env.pop("DEEPSEEK_API_KEY", None)
    results = ROOT / "TestResults"
    results.mkdir(exist_ok=True)
    with TemporaryDirectory(dir=results) as tmp:
        app = build(Path(tmp), env)
        for life in (12, 3):
            path = Path(tmp) / f"observations-{life}.jsonl"
            subprocess.run(["dotnet", app, str(life), path], cwd=ROOT, check=True, env=env)
            compare(path, life)


if __name__ == "__main__":
    main()
