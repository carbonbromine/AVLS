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
ACTIVITY = "Avls.Life.Activity"
LIFE = "Avls.LifeCorePrototype"
MIND, MEMORY, DM, AGENT, CONDUCTOR, PARTICIPATION = [
    "Avls.Life." + part for part in ("Mind", "Memory", "Dm", "Agent", "Conductor", "Participation")
]
PAYMENTS = "Avls.Life.Payments"
WORLD = "Avls.Life.World"
PROVIDERS = ["Avls.Life." + part for part in ("Body", "Transit", "Commerce", "Messenger", "Projects", "Society")]
LAB = "Avls.MindLab"
EXPECTED = {
    KERNEL: [],
    HOST: [KERNEL],
    SDK: [KERNEL, HOST],
    GEN: [],
    ACTIVITY: [SDK, GEN],
    MIND: [SDK, GEN],
    MEMORY: [SDK, GEN, MIND],
    DM: [SDK, GEN, MIND, ACTIVITY],
    AGENT: [],
    CONDUCTOR: [SDK, MIND, AGENT, DM],
    PARTICIPATION: [SDK, GEN, ACTIVITY],
    PAYMENTS: [SDK],
    WORLD: [SDK, GEN, MIND, ACTIVITY, PARTICIPATION, PAYMENTS],
    **{name: [SDK, GEN, MIND, ACTIVITY, PARTICIPATION] +
       ([PAYMENTS] if name in ("Avls.Life.Commerce", "Avls.Life.Transit", "Avls.Life.Society") else []) for name in PROVIDERS},
    LAB: [SDK, GEN, PAYMENTS, ACTIVITY, MIND, MEMORY, DM, AGENT, CONDUCTOR, WORLD, *PROVIDERS],
    "Avls.DeviceSimulation": [KERNEL],
    **{name: [SDK, GEN] for name in PLUGINS},
    LIFE: [SDK, GEN, *PLUGINS],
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
        if name.startswith("Avls.Life.") or name in (LIFE, LAB):
            code = re.sub(r"//[^\n]*|/\*.*?\*/", "", source, flags=re.S)
            require(not re.search(r"\bAvls\s*\.\s*(Kernel|Hosting)\b", code), f"{file}: direct kernel or host use")
            if name.startswith("Avls.Life."):
                require(not re.search(r"\b(RecordedMindPlugin|RecordedProfile|Avls\s*\.\s*MindLab)\b", code),
                        f"{file}: archived experiments must stay in MindLab")
            if name == MIND:
                require(file.is_relative_to(ROOT / "src" / MIND), f"{file}: no linked sample implementation")
            if name == AGENT:
                require(not re.search(r"\bAvls\s*\.\s*Framework\b", code), f"{file}: agent cannot own an SDK client")
                require(not re.search(r"\bAvls\s*\.\s*Life\s*\.\s*(Mind|Dm|Conductor)\b", code),
                        f"{file}: transport and templates cannot import role or semantic policy")
                require(not re.search(r'\b(MindPrompts|MeaningPrompts|PlanningCharacter|MeaningInterpreter|RoleView|AgendaEdit)\b|'
                                      r'"(read_earlier|arrange|express|check_reading)"|【人设】|【当下感受】', code),
                        f"{file}: domain prompts and tools belong to their callers")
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
