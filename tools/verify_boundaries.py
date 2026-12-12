"""核查 Release 实际编译项、直接项目与包依赖，以及插件源码边界。"""
import json
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
GEN = "Avls.Framework.Generators"
SDK = "Avls.Framework"
HOST = "Avls.Hosting"
KERNEL = "Avls.Kernel"
PLUGINS = ["Avls.Life." + x for x in ("Health", "Attention", "Work", "Perception")]
LIFE = "Avls.LifeCorePrototype"
MODEL = "Avls.LifeModel"
DECISIONS = "Avls.Decisions"
TOWN = "Avls.Town"
DAYBOOK = "Avls.Daybook"
DOMAINS = ["Avls." + x for x in ("LifeCore", "LifeEdges", "WorldCore", "Activities")]
EXPECTED = {
    KERNEL: [],
    HOST: [KERNEL],
    SDK: [KERNEL, HOST],
    GEN: [],
    "Avls.DeviceSimulation": [KERNEL],
    **{name: [SDK, GEN] for name in PLUGINS},
    LIFE: [SDK, GEN, *PLUGINS],
    MODEL: [],
    **{name: [SDK, GEN, MODEL] for name in DOMAINS},
    DECISIONS: [MODEL],
    TOWN: [SDK, MODEL, *DOMAINS, DECISIONS],
    DAYBOOK: [TOWN],
    "Avls.Benchmarks": [KERNEL, HOST, SDK],
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def run(*args):
    return subprocess.check_output(["dotnet", *map(str, args)], cwd=ROOT).decode("utf-8-sig")


def verify(project, projects):
    name = project.stem
    # 使用 MSBuild 求值，不能让条件引用、链接编译项或 Directory.Build.targets 逃过检查。
    raw = run("msbuild", project, "-nologo", "-p:Configuration=Release",
              "-getItem:Compile", "-getItem:ProjectReference", "-getItem:PackageReference",
              "-getItem:Reference", "-getProperty:GenerateDocumentationFile",
              "-getProperty:Nullable", "-getProperty:TreatWarningsAsErrors")
    if len(sys.argv) > 1:
        dest = Path(sys.argv[1])
        dest.mkdir(exist_ok=True, parents=True)
        (dest / f"{name}.json").write_text(raw, encoding="utf-8")
    data = json.loads(raw)
    require(data["Properties"] == dict(GenerateDocumentationFile="true", Nullable="enable",
                                       TreatWarningsAsErrors="true"), f"{name}: compiler settings changed")
    items = data["Items"]
    deps = items["ProjectReference"]
    actual = sorted(Path(ref["FullPath"]).resolve() for ref in deps)
    require(actual == sorted(projects[target] for target in EXPECTED[name]), f"{name}: {actual}")
    require(not items["PackageReference"], f"{name}: unexpected package")
    references = [ref["Identity"] for ref in items["Reference"]]
    expected = ["Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp"] if name == GEN else []
    require(sorted(references) == expected, f"{name}: unexpected assemblies {references}")
    for ref in items["Reference"]:
        hint = ref["HintPath"].replace("\\", "/")
        require(ref["Private"].lower() == "false" and hint.endswith("/Roslyn/bincore/" + ref["Identity"] + ".dll"),
                f"{name}: use SDK Roslyn without copying it")
    for ref in deps:
        if Path(ref["FullPath"]).stem == GEN:
            require(ref.get("OutputItemType") == "Analyzer" and ref.get("ReferenceOutputAssembly") == "false",
                    f"{name}: generator must only run at build time")
        else:
            require(ref.get("ReferenceOutputAssembly", "true") == "true", f"{name}: missing runtime reference")

    files = [Path(item["FullPath"]) for item in items["Compile"]]
    require(files and all(p.is_file() for p in files), f"{name}: invalid compile set")
    for file in files:
        source = file.read_text(encoding="utf-8-sig")
        # 源码检查补充程序集门禁，例如未使用的 using 不会出现在 AssemblyRef 中。
        if name in [*PLUGINS, LIFE, MODEL, *DOMAINS, DECISIONS, TOWN, DAYBOOK]:
            code = re.sub(r"//[^\n]*|/\*.*?\*/", "", source, flags=re.S)
            require(not re.search(r"\bAvls\s*\.\s*(Kernel|Hosting)\b", code), f"{file}: direct kernel or host use")
            if name in DOMAINS:
                require(not re.search(r"\b(System\s*\.\s*Net|HttpClient|Avls\s*\.\s*Decisions)\b", code),
                        f"{file}: network and decisions belong outside domain transactions")
    print(f"{name}  Compile={len(files)}  PackageReference=0  Projects={','.join(EXPECTED[name]) or '-'}")


if __name__ == "__main__":
    projects = {}
    for folder in ("src", "samples", "tools"):
        for p in (ROOT / folder).glob("*/*.csproj"):
            require(p.stem not in projects, f"Duplicate project: {p}")
            projects[p.stem] = p.resolve()
    require(projects.keys() == EXPECTED.keys(), f"Unreviewed projects: {projects.keys() ^ EXPECTED.keys()}")
    sln = run("sln", "Avls.sln", "list").replace("\\", "/").splitlines()
    for path in projects.values():
        require(path.relative_to(ROOT).as_posix() in sln, f"Missing from solution: {path}")
        verify(path, projects)
    print("Dependency checks passed.")
