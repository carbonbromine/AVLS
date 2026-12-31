"""提取三份手册中的 C# 代码，分别用真实程序集和所需的增量生成器严格编译并运行。"""
import argparse
import re
import subprocess
from pathlib import Path
from xml.sax.saxutils import quoteattr

ROOT = Path(__file__).resolve().parents[1]


def verify(avls: Path):
    gen = avls / "Avls.Framework.Generators/Avls.Framework.Generators.csproj"
    for name, assembly in [("mind", "Avls.Life.Mind"), ("mind_framework", "Avls.Life.Mind.Framework"),
                           ("external_mind", "Avls.Life.Mind.Proposals")]:
        file = ROOT / "docs/dev" / f"{name}_dev_doc.md"
        examples = re.findall(r"```csharp\n([\s\S]*?)```", file.read_text(encoding="utf-8-sig"))
        if not examples:
            raise ValueError(f"缺少 C# 示例 {file}")
        for n, text in enumerate(examples, 1):
            work = ROOT / ".artifacts/handbook" / f"{name}-{n}"
            work.mkdir(parents=True, exist_ok=True)
            project = work / "Example.csproj"
            ref = ROOT / "src" / assembly / f"{assembly}.csproj"
            generator = ""
            if name == "mind_framework":
                generator = f'<ProjectReference Include={quoteattr(str(gen))} OutputItemType="Analyzer" ReferenceOutputAssembly="false" />'
            project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup>
    <ProjectReference Include={quoteattr(str(ref))} />
    {generator}
  </ItemGroup>
</Project>
""", encoding="utf-8")
            (work / "Program.cs").write_text(text, encoding="utf-8")
            print(f"--- {file.name} / {n} ---", flush=True)
            subprocess.run(["dotnet", "build", str(project), "-c", "Release", "-m:1", "--disable-build-servers",
                            "-warnaserror", f"-p:AvlsSource={avls}"], cwd=ROOT, check=True)
            subprocess.run(["dotnet", str(work / "bin/Release/net9.0/Example.dll")], cwd=ROOT, check=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--avls-source", type=Path, default=ROOT.parent / "src")
    verify(parser.parse_args().avls_source.resolve())
