"""可选多人长时验收。八位角色按原窗口独立取样，分别从两个装配顺序和分段长度到达同一时刻。"""
import argparse
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from verify_mind import ROOT

PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../../samples/Avls.MindLab/Avls.MindLab.csproj" />
    <Compile Include="../../tools/probes/CommunityTrial.cs" Link="Program.cs" />
  </ItemGroup>
</Project>
"""


def main():
    options = argparse.ArgumentParser()
    options.add_argument("--society", action="store_true", help="加入面对面交流、协商和私人印象")
    options.add_argument("--minutes", type=int)
    args = options.parse_args()
    minutes = args.minutes or (30 if args.society else 120)
    env = os.environ.copy()
    env.pop("DEEPSEEK_API_KEY", None)
    work = ROOT / "TestResults"
    work.mkdir(exist_ok=True)
    name = "society-fair" if args.society else "commons-refill"
    setup = ROOT / "samples/Avls.MindLab/Environments" / (name + ".json")
    with TemporaryDirectory(dir=work, prefix="community-") as tmp:
        project = Path(tmp) / "CommunityTrial.csproj"
        project.write_text(PROJECT, encoding="utf-8")
        artifacts = Path(tmp) / "output"
        subprocess.run(["dotnet", "build", project, "-c", "Release", "--artifacts-path", artifacts, "-warnaserror"],
                       check=True, cwd=ROOT, env=env)
        dll = artifacts / "bin/CommunityTrial/release/CommunityTrial.dll"
        subprocess.run(["dotnet", dll, setup, str(minutes)], check=True, cwd=ROOT, env=env)


if __name__ == "__main__":
    main()
