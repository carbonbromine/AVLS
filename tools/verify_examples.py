"""提取模块手册、R4.1 专题、Life Core 说明和 Primitives 入门的 C# 示例，使用正式生成器编译运行。"""
import re
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "TestResults" / "Handbook"
OUT.mkdir(exist_ok=True, parents=True)
usings, statements, declarations = set(), [], []
docs = sorted((ROOT / "docs/dev").glob("*_dev_doc.md"))
if len(docs) != 9:
    raise ValueError(f"Expected nine handbooks, found {len(docs)}")
docs.extend(ROOT / "docs/dev" / name for name in ("batch_r41.md", "policy_r41.md", "activity.md"))
docs.extend(ROOT / "docs/dev" / name for name in (
    "mind.md", "mind_memory.md", "mind_dm.md", "mind_agent.md", "mind_participation.md",
    "mind_environment.md", "mind_commerce.md", "mind_im.md", "mind_life_loop.md", "mind_motivation.md",
    "mind_purpose.md", "mind_value.md", "mind_interruption.md", "mind_resumption.md", "mind_portfolio.md",
    "mind_reflection.md", "mind_identity.md", "mind_values.md", "mind_subjective.md", "mind_habitat.md",
    "mind_economy.md", "mind_roster.md", "mind_community.md", "mind_society.md", "mind_guide.md"))
docs.append(ROOT / "src/Avls.Kernel/Foundation/Primitives/README.md")
for path in docs:
    examples = re.findall(r"```csharp\n([\s\S]*?)```", path.read_text(encoding="utf-8-sig"))
    if not examples:
        raise ValueError(f"No C# example in {path}")
    for code in examples:
        # 仅提升命名空间导入，保留 using var 对象的块级释放语义。
        imports = r"(?m)^using [\w.]+;\s*$"
        usings.update(line.strip() for line in re.findall(imports, code))
        code = re.sub(imports, "", code).strip()
        declaration = code.find("/// <summary>")
        if declaration >= 0:
            declarations.append(code[declaration:])
            code = code[:declaration]
        statements.append('Console.WriteLine("' + path.stem + '");\n{\n' + code + '\n}')
(OUT / "Program.cs").write_text("\n".join([*sorted(usings), *statements, *declarations]), encoding="utf-8")
project = OUT / "Handbook.csproj"
project.write_text("""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../../src/Avls.Kernel/Avls.Kernel.csproj" />
    <ProjectReference Include="../../src/Avls.Hosting/Avls.Hosting.csproj" />
    <ProjectReference Include="../../src/Avls.Framework/Avls.Framework.csproj" />
    <ProjectReference Include="../../src/Avls.Life.Activity/Avls.Life.Activity.csproj" />
    <ProjectReference Include="../../samples/Avls.MindLab/Avls.MindLab.csproj" />
    <ProjectReference Include="../../src/Avls.Framework.Generators/Avls.Framework.Generators.csproj"
                      OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
  </ItemGroup>
</Project>
""", encoding="utf-8")
subprocess.run(["dotnet", "build", str(project), "-c", "Release", "-warnaserror"], check=True, cwd=ROOT)
subprocess.run(["dotnet", str(OUT / "bin/Release/net9.0/Handbook.dll")], check=True, cwd=ROOT)
